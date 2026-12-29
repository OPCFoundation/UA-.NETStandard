// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Opc.Ua.Schema.Model;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Generates client API code for the services defined in the model.
    /// </summary>
    internal sealed class ClientApiGenerator : IGenerator
    {
        /// <summary>
        /// Create client api generator.
        /// </summary>
        public ClientApiGenerator(IGeneratorContext context)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
        }

        /// <summary>
        /// Returns the service sets available.
        /// </summary>
        private static List<ServiceSet> ServiceSets =>
        [
            new ServiceSet("AttributeServiceSet", [], EmitClass: false, ServiceCategory.Attribute),
            new ServiceSet("ViewServiceSet", [], EmitClass: false, ServiceCategory.View),
            new ServiceSet("MethodServiceSet", [], EmitClass: false, ServiceCategory.Method),
            new ServiceSet("MonitoredItemServiceSet", [], EmitClass: false, ServiceCategory.MonitoredItem),
            new ServiceSet("SubscriptionServiceSet", [], EmitClass: false, ServiceCategory.Subscription),
            new ServiceSet("NodeManagementServiceSet", [], EmitClass: false, ServiceCategory.NodeManagement),
            new ServiceSet("QueryServiceSet", [], EmitClass: false, ServiceCategory.Query),
            SessionServiceSet,
            new ServiceSet("Discovery", [], ServiceCategory.Discovery),
            new ServiceSet("Registration", [], ServiceCategory.Registration)
        ];

        private static ServiceSet SessionServiceSet => new(
            "Session",
            [
                "IAttributeServiceSetClientMethods",
                "IViewServiceSetClientMethods",
                "IMethodServiceSetClientMethods",
                "IMonitoredItemServiceSetClientMethods",
                "ISubscriptionServiceSetClientMethods",
                "INodeManagementServiceSetClientMethods",
                "IQueryServiceSetClientMethods"
            ],
            [ServiceCategory.Session, ServiceCategory.Test],
            [
                ServiceCategory.Session,
                ServiceCategory.Attribute,
                ServiceCategory.View,
                ServiceCategory.Method,
                ServiceCategory.MonitoredItem,
                ServiceCategory.Subscription,
                ServiceCategory.NodeManagement,
                ServiceCategory.Query,
                ServiceCategory.Test
            ]);

        /// <inheritdoc/>
        public IEnumerable<Resource> Emit()
        {
            List<ServiceSet> serviceSets = ServiceSets;
            string fileName = Path.Combine(
                m_context.OutputFolder,
                CoreUtils.Format("{0}.Client.g.cs", Constants.CoreNamespacePrefix));
            using TextWriter writer = m_context.FileSystem.CreateTextWriter(fileName);
            using var templateWriter = new TemplateWriter(writer);
            var template = new Template(templateWriter, ClientApiTemplates.File);

            template.AddReplacement(Tokens.Prefix, Constants.CoreNamespacePrefix);
            template.AddReplacement(Tokens.Namespace, Constants.CoreNamespace);

            template.AddReplacement(
                Tokens.ServiceSets,
                ClientApiTemplates.ServiceSet,
                serviceSets,
                onLoad: SelectServiceSetTemplate,
                onWrite: WriteTemplate_ClientApiServiceSet);

            template.Render();
            return [fileName.AsTextFileResource()];
        }

        /// <summary>
        /// Emits only the client assembly's partial classes, using the same service set and
        /// request fields as the SessionClient methods in Core.
        /// </summary>
        internal void EmitSessionServices()
        {
            Service[] services = m_context.ModelDesign.GetListOfServices(SessionServiceSet.ClassCategories);
            Service[] operations = [.. services.Where(service => !IsSessionControl(service))];
            string fileName = Path.Combine(m_context.OutputFolder, "Session.Services.g.cs");
            using TextWriter writer = m_context.FileSystem.CreateTextWriter(fileName);
            using var templateWriter = new TemplateWriter(writer);
            var template = new Template(templateWriter, ClientApiTemplates.SessionServices);
            template.AddReplacement(Tokens.Prefix, Constants.CoreNamespacePrefix);
            template.AddReplacement(
                Tokens.SessionOverrides,
                ClientApiTemplates.SessionOverride,
                operations,
                context => WriteForwardMethod(context, isOverride: true));
            // The engine receives Publish and Republish before ordered conversion.
            template.AddReplacement(
                Tokens.SubscriptionMethods,
                ClientApiTemplates.ForwardMethod,
                services.Where(service => service.Category == ServiceCategory.Subscription &&
                    service.Name is not ("Publish" or "Republish")),
                context => WriteForwardMethod(context, isOverride: false));
            template.AddReplacement(
                Tokens.ControlMethods,
                ClientApiTemplates.ForwardMethod,
                services.Where(IsSessionControl),
                context => WriteForwardMethod(context, isOverride: false));
            template.AddReplacement(
                Tokens.DeliveryMethods,
                ClientApiTemplates.DeliveryMethod,
                operations,
                WriteDeliveryMethod);

            var controls = new List<string>();
            foreach (Service service in services)
            {
                if (IsSessionControl(service))
                {
                    controls.Add($"global::Opc.Ua.{service.Name}Request");
                }
                else if (ReleaseField(service) is string field)
                {
                    controls.Add($"global::Opc.Ua.{service.Name}Request {{ {field}: true }}");
                }
            }
            template.AddReplacement(Tokens.ControlRequests, string.Join(" or\n                ", controls));
            template.Render();
        }

        private static bool IsSessionControl(Service service)
        {
            return service.Name is "CreateSession" or "ActivateSession" or "CloseSession" or "Cancel";
        }

        private static string? ReleaseField(Service service)
        {
            return service.Request?.Fields?.FirstOrDefault(field =>
                field.Name is "ReleaseContinuationPoint" or "ReleaseContinuationPoints")?.Name;
        }

        private bool WriteDeliveryMethod(IWriteContext context)
        {
            var service = (Service)context.Target;
            if (service.Request?.Fields is not { Length: > 0 } fields || fields[0].Name != kRequestHeaderField)
            {
                throw new InvalidOperationException($"The {service.Name} request must start with a request header.");
            }

            context.Template.AddReplacement(Tokens.PreparedArguments, string.Join(", ", fields.Select(field =>
                field.Name == kRequestHeaderField ? "useDefaults ? null : prepared.RequestHeader" :
                    $"prepared.{field.Name}").Append("token")));
            return WriteTemplate_ClientApiMethod(context, "public", cloneReadHeader: service.Name == "Read");
        }

        private bool WriteForwardMethod(IWriteContext context, bool isOverride)
        {
            var service = (Service)context.Target;
            context.Template.AddReplacement(Tokens.ListOfInputArguments, string.Join(", ",
                service.Request!.Fields.Select(field => field.Name.ToLowerCamelCase()).Append("ct")));
            if (isOverride)
            {
                context.Template.AddReplacement(Tokens.DeliveryBypass,
                    ReleaseField(service) is string fieldName ? $" || {fieldName.ToLowerCamelCase()}" : string.Empty);
            }
            else
            {
                context.Template.AddReplacement(Tokens.ForwardTarget,
                    service.Name == "TransferSubscriptions" ? "m_session.ControlServices" : "m_session");
            }
            return WriteTemplate_ClientApiMethod(context, isOverride ? "public override" : "public");
        }

        /// <summary>
        /// Selects the appropriate template based on whether
        /// the service set should emit a class or only an interface.
        /// </summary>
        private static TemplateString SelectServiceSetTemplate(ILoadContext context)
        {
            if (context.Target is ServiceSet serviceSet &&
                !serviceSet.EmitClass)
            {
                return ClientApiTemplates.ServiceSetInterfaceOnly;
            }

            return context.TemplateString;
        }

        /// <summary>
        /// Writes the client API service set.
        /// </summary>
        private bool WriteTemplate_ClientApiServiceSet(IWriteContext context)
        {
            if (context.Target is not ServiceSet serviceSet)
            {
                return false;
            }

            // get service types for interface (may be a subset).
            Service[] interfaceServiceTypes = m_context.ModelDesign.GetListOfServices(serviceSet.InterfaceCategories);
            if (interfaceServiceTypes.Length == 0 && serviceSet.BaseInterfaces.Length == 0)
            {
                return false;
            }

            context.Template.AddReplacement(Tokens.ServiceSet, serviceSet.Name);

            string baseInterfaces = serviceSet.BaseInterfaces.Length > 0
                ? " :\n        " +
                    string.Join(",\n        ", serviceSet.BaseInterfaces.Select(
                        b => CoreUtils.Format("global::Opc.Ua.{0}", b)))
                : string.Empty;
            context.Template.AddReplacement(Tokens.BaseInterfaces, baseInterfaces);

            context.Template.AddReplacement(
                Tokens.ClientMethod,
                ClientApiTemplates.InterfaceMethods,
                interfaceServiceTypes,
                context => WriteTemplate_ClientApiMethod(context, modifiers: null));

            if (serviceSet.EmitClass)
            {
                // get service types for class (may include inherited categories).
                Service[] classServiceTypes = m_context.ModelDesign.GetListOfServices(serviceSet.ClassCategories);
                if (classServiceTypes.Length == 0)
                {
                    return false;
                }

                context.Template.AddReplacement(
                    Tokens.ClientApi,
                    ClientApiTemplates.Methods,
                    classServiceTypes,
                    context => WriteTemplate_ClientApiMethod(context, "public virtual async"));
            }

            return context.Template.Render();
        }

        /// <summary>
        /// Writes a client API method.
        /// </summary>
        private bool WriteTemplate_ClientApiMethod(
            IWriteContext context, string? modifiers, bool cloneReadHeader = false)
        {
            m_context.Options.Cancellation.ThrowIfCancellationRequested();
            if (context.Target is not Service serviceType)
            {
                return false;
            }

            context.Template.AddReplacement(Tokens.Name, serviceType.Name);
            context.Template.AddReplacement(Tokens.Namespace, Constants.CoreNamespace);

            context.Template.AddReplacement(
                Tokens.ClientMethodAsync,
                [serviceType],
                context => LoadTemplate_AsyncParameters(context, modifiers));

            context.Template.AddReplacement(
                Tokens.RequestParameters,
                [serviceType],
                context => LoadTemplate_RequestParameters(context, cloneReadHeader));

            return context.Template.Render();
        }

        /// <summary>
        /// Writes an asynchronous method declaration.
        /// </summary>
        private TemplateString? LoadTemplate_AsyncParameters(
            ILoadContext context,
            string? modifiers)
        {
            if (context.Target is not Service serviceType)
            {
                return null;
            }

            List<string> types = [];
            List<string> names = [];

            CollectParameters(serviceType.Request, types, names);

            types.Add("global::System.Threading.CancellationToken");
            names.Add("ct");

            if (modifiers != null)
            {
                context.Out.Write("{0} ", modifiers);
            }

            context.Out.WriteLine(
                "global::System.Threading.Tasks.ValueTask<{0}Response> {1}Async(",
                serviceType.Name,
                serviceType.Name);

            WriteParameters(context, types, names);

            // write closing semicolon for interface.
            if (modifiers == null)
            {
                context.Out.WriteLine(";");
            }

            return null;
        }

        /// <summary>
        /// Copies the request parameters into the request object.
        /// </summary>
        private static TemplateString? LoadTemplate_RequestParameters(ILoadContext context, bool cloneReadHeader)
        {
            if (context.Target is not Service serviceType)
            {
                return null;
            }

            if (serviceType.Request?.Fields != null)
            {
                foreach (Parameter field in serviceType.Request.Fields)
                {
                    context.Out.Write("request.");
                    context.Out.Write(field.Name);
                    context.Out.Write(" = ");
                    // Read skips the request clone. Batching must not update the caller's header.
                    context.Out.Write(cloneReadHeader && field.Name == kRequestHeaderField
                        ? "(global::Opc.Ua.RequestHeader?)requestHeader?.Clone()"
                        : field.Name.ToLowerCamelCase());
                    if (field.Name == kRequestHeaderField)
                    {
                        // The request constructor already created a default header:
                        // keep it when the caller passes none, instead of replacing
                        // it with null and letting UpdateRequestHeader create another.
                        context.Out.Write(" ?? request.");
                        context.Out.Write(field.Name);
                    }
                    context.Out.WriteLine(";");
                }
            }

            return null;
        }

        /// <summary>
        /// Collects the parameters to write.
        /// </summary>
        private void CollectParameters(
            DataTypeDesign? dataType,
            List<string> types,
            List<string> names)
        {
            Parameter[]? fields = dataType?.Fields;
            if (fields != null)
            {
                foreach (Parameter field in fields)
                {
                    DataTypeDesign? datatype = field.DataTypeNode;
                    string typeName = datatype!.GetDotNetTypeName(
                        field.ValueRank,
                        m_context.ModelDesign.TargetNamespace.Value,
                        m_context.ModelDesign.Namespaces,
                        nullable: NullableAnnotation.Nullable,
                        useMatrixTypeInsteadOfVariant: datatype!.SupportsMatrixOf());

                    types.Add(typeName);
                    names.Add(field.Name.ToLowerCamelCase());
                }
            }
        }

        /// <summary>
        /// Writes a set of method parameters.
        /// </summary>
        private static void WriteParameters(
            ILoadContext context,
            List<string> types,
            List<string> names)
        {
            for (int ii = 0; ii < types.Count; ii++)
            {
                string typeName = types[ii];

                context.Out.Write("    {0} {1}", typeName, names[ii]);

                if (ii < types.Count - 1)
                {
                    context.Out.WriteLine(",");
                }
                else
                {
                    context.Out.Write(")");
                }
            }
        }

        /// <summary>
        /// A set of services that are grouped into a single interface.
        /// </summary>
        private sealed record class ServiceSet(
            string Name,
            string[] BaseInterfaces,
            ServiceCategory[] InterfaceCategories,
            ServiceCategory[] ClassCategories,
            bool EmitClass = true)
        {
            public ServiceSet(string Name, string[] BaseInterfaces, params ServiceCategory[] Categories)
                : this(Name, BaseInterfaces, Categories, Categories, EmitClass: true)
            {
            }

            public ServiceSet(string Name, string[] BaseInterfaces, bool EmitClass, params ServiceCategory[] Categories)
                : this(Name, BaseInterfaces, Categories, Categories, EmitClass)
            {
            }
        }

        private const string kRequestHeaderField = "RequestHeader";
        private readonly IGeneratorContext m_context;
    }
}
