// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua
{
    /// <summary>
    /// Stores a list of cached endpoints.
    /// </summary>
    public partial class ConfiguredEndpointCollection : ICloneable
    {
        /// <summary>
        /// Initializes the object with its default endpoint configuration.
        /// </summary>
        public ConfiguredEndpointCollection(EndpointConfiguration configuration)
            : this()
        {
            DefaultConfiguration = (EndpointConfiguration)configuration.Clone();
        }

        /// <summary>
        /// Initializes the object from an application configuration.
        /// </summary>
        public ConfiguredEndpointCollection(ApplicationConfiguration configuration)
            : this()
        {
            DefaultConfiguration = EndpointConfiguration.Create(configuration);

            if (configuration.ClientConfiguration != null)
            {
                m_discoveryUrls = [.. configuration.ClientConfiguration.WellKnownDiscoveryUrls];
            }
        }

        /// <summary>
        /// Loads a collection of endpoints from a file and overrides the endpoint configuration.
        /// </summary>
        public static ConfiguredEndpointCollection Load(
            ApplicationConfiguration configuration,
            string filePath,
            ITelemetryContext telemetry)
        {
            return Load(configuration, filePath, false, telemetry);
        }

        /// <summary>
        /// Loads a collection of endpoints from a file and overrides the endpoint configuration.
        /// </summary>
        public static ConfiguredEndpointCollection Load(
            ApplicationConfiguration configuration,
            string filePath,
            bool overrideConfiguration,
            ITelemetryContext telemetry)
        {
            ConfiguredEndpointCollection endpoints = Load(filePath, telemetry);

            endpoints.DefaultConfiguration = EndpointConfiguration.Create(configuration);

            // override the settings in the configuration.
            foreach (ConfiguredEndpoint endpoint in endpoints.Endpoints)
            {
                if (endpoint.Configuration == null || overrideConfiguration)
                {
                    endpoint.Update(endpoints.DefaultConfiguration);
                }
            }

            return endpoints;
        }

        /// <summary>
        /// Loads a collection of endpoints from a file.
        /// </summary>
        public static ConfiguredEndpointCollection Load(
            string filePath,
            ITelemetryContext telemetry)
        {
            // load from file.
            ConfiguredEndpointCollection endpoints;
            using (Stream stream = File.OpenRead(filePath))
            {
                endpoints = Load(stream, telemetry);
            }
            endpoints.m_filepath = filePath;

            // remove invalid endpoints and ensure server descriptions are consistent.
            var endpointsToRemove = new List<ConfiguredEndpoint>();
            var servers = new Dictionary<string, ApplicationDescription>();

            foreach (ConfiguredEndpoint endpoint in endpoints.m_endpoints)
            {
                if (endpoint.Description == null)
                {
                    endpointsToRemove.Add(endpoint);
                    continue;
                }

                // set a default value for the server.
                if (endpoint.Description.Server == null)
                {
                    endpoint.Description.Server = new ApplicationDescription
                    {
                        ApplicationType = ApplicationType.Server
                    };
                }

                // set a default for application uri.
                if (string.IsNullOrEmpty(endpoint.Description.Server.ApplicationUri))
                {
                    endpoint.Description.Server.ApplicationUri = endpoint.Description.EndpointUrl;
                }

                if (endpoint.Description.Server.DiscoveryUrls.IsEmpty)
                {
                    string? discoveryUrl = endpoint.Description.EndpointUrl;

                    if (discoveryUrl != null)
                    {
                        if (Utils.IsUriHttpRelatedScheme(discoveryUrl))
                        {
                            discoveryUrl += ConfiguredEndpoint.DiscoverySuffix;
                        }

                        endpoint.Description.Server.DiscoveryUrls =
                            endpoint.Description.Server.DiscoveryUrls.AddItem(discoveryUrl);
                    }
                }

                // normalize transport profile uri.
                if (endpoint.Description.TransportProfileUri != null)
                {
                    endpoint.Description.TransportProfileUri = Profiles.NormalizeUri(
                        endpoint.Description.TransportProfileUri);
                }

                // ApplicationUri was set from EndpointUrl above when missing. If both are null
                // the dictionary lookup throws ArgumentNullException, matching legacy behavior.
                string applicationUri = endpoint.Description.Server.ApplicationUri!;

                if (!servers.TryGetValue(
                    applicationUri,
                    out ApplicationDescription? server))
                {
                    // use the first description in the file as the correct master.
                    server = endpoint.Description.Server;

                    servers[applicationUri] = server;

                    // check if the server uri needs to be made globally unique.
                    string updatedUri = Utils.UpdateInstanceUri(applicationUri);
                    server.ApplicationUri = updatedUri;
                    servers[updatedUri] = server;
                    continue;
                }

                endpoint.Description.Server = (ApplicationDescription)server.Clone();
            }

            // remove invalid endpoints.
            foreach (ConfiguredEndpoint endpoint in endpointsToRemove)
            {
                endpoints.Remove(endpoint);
            }

            // return processed collection.
            return endpoints;
        }

        /// <summary>
        /// Loads a collection of endpoints from a stream.
        /// </summary>
        public static ConfiguredEndpointCollection Load(
            Stream istrm,
            ITelemetryContext telemetry)
        {
            try
            {
                using IDisposable scope = AmbientMessageContext.SetScopedContext(telemetry);
                IServiceMessageContext context = AmbientMessageContext.CurrentContext ??
                    ServiceMessageContext.CreateEmpty(telemetry);
                using var parser = new XmlParser(typeof(ConfiguredEndpointCollection), istrm, context);
                var endpoints = new ConfiguredEndpointCollection();
                endpoints.Decode(parser);

                foreach (ConfiguredEndpoint endpoint in endpoints)
                {
                    if (endpoint.Description?.TransportProfileUri != null)
                    {
                        endpoint.Description.TransportProfileUri = Profiles.NormalizeUri(
                                endpoint.Description.TransportProfileUri);
                    }
                }

                return endpoints;
            }
            catch (Exception e)
            {
                ILogger logger = telemetry.CreateLogger<ConfiguredEndpointCollection>();
                if (logger.IsEnabled(LogLevel.Error))
                {
                    logger.ConfiguredEndpointsLogMessage0(e.Message);
                }
                throw;
            }
        }

        /// <summary>
        /// Saves a collection of endpoints the file that it was loaded from.
        /// </summary>
        public void Save()
        {
            Save(m_filepath!);
        }

        /// <summary>
        /// Saves a collection of endpoints to a file.
        /// </summary>
        public void Save(string filePath)
        {
            using (Stream stream = File.Open(filePath, FileMode.Create))
            {
                Save(stream);
            }
            m_filepath = filePath;
        }

        /// <summary>
        /// Saves a collection of endpoints to a stream.
        /// </summary>
        public void Save(Stream ostrm)
        {
            IServiceMessageContext context = AmbientMessageContext.CurrentContext ??
                ServiceMessageContext.CreateEmpty(null!);
            using var writer = XmlWriter.Create(ostrm, Utils.DefaultXmlWriterSettings());
            using var encoder = new XmlEncoder(typeof(ConfiguredEndpointCollection), writer, context);
            Encode(encoder);
            encoder.Close();
        }

        /// <summary>
        /// Determines the index of a specific item in the <see cref="IList{T}"/>.
        /// </summary>
        /// <param name="item">The object to locate in the <see cref="IList{T}"/>.</param>
        /// <returns>
        /// The index of <paramref name="item"/> if found in the list; otherwise, -1.
        /// </returns>
        public int IndexOf(ConfiguredEndpoint item)
        {
            for (int ii = 0; ii < m_endpoints.Count; ii++)
            {
                if (ReferenceEquals(item, m_endpoints[ii]))
                {
                    return ii;
                }
            }

            return -1;
        }

        /// <summary>
        /// Inserts an item to the <see cref="System.Collections.IList"/> at the specified index.
        /// </summary>
        /// <param name="index">The zero-based index at which <paramref name="item"/> should be inserted.</param>
        /// <param name="item">The object to insert into the <see cref="System.Collections.IList"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// 	<paramref name="index"/> is not a valid index in the <see cref="System.Collections.IList"/>.</exception>
        /// <exception cref="NotSupportedException">The <see cref="System.Collections.IList"/> is read-only.</exception>
        public void Insert(int index, ConfiguredEndpoint item)
        {
            Insert(item, index);
        }

        /// <summary>
        /// Removes the <see cref="System.Collections.IList"/> item at the specified index.
        /// </summary>
        /// <param name="index">The zero-based index of the item to remove.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// 	<paramref name="index"/> is not a valid index in the <see cref="System.Collections.IList"/>.</exception>
        /// <exception cref="NotSupportedException">The <see cref="System.Collections.IList"/> is read-only.</exception>
        public void RemoveAt(int index)
        {
            if (index < 0 || index >= m_endpoints.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            Remove(m_endpoints[index]);
        }

        /// <summary>
        /// Gets or sets the <see cref="ConfiguredEndpoint"/> at the specified index.
        /// </summary>
        /// <value>The <see cref="ConfiguredEndpoint"/> at the index</value>
        /// <exception cref="NotImplementedException"></exception>
        public ConfiguredEndpoint this[int index]
        {
            get => m_endpoints[index];
            set => throw new NotImplementedException();
        }

        /// <summary>
        /// Removes all items from the <see cref="ICollection{T}"/>.
        /// </summary>
        /// <exception cref="NotSupportedException">The <see cref="ICollection{T}"/> is read-only. </exception>
        public void Clear()
        {
            m_endpoints.Clear();
        }

        /// <summary>
        /// Determines whether the <see cref="ICollection{T}"/> contains a specific value.
        /// </summary>
        /// <param name="item">The object to locate in the <see cref="ICollection{T}"/>.</param>
        /// <returns>
        /// true if <paramref name="item"/> is found in the <see cref="ICollection{T}"/>; otherwise, false.
        /// </returns>
        public bool Contains(ConfiguredEndpoint item)
        {
            for (int ii = 0; ii < m_endpoints.Count; ii++)
            {
                if (ReferenceEquals(item, m_endpoints[ii]))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Copies the elements of the <see cref="ICollection{T}"/> to an
        /// <see cref="Array"/>, starting at a particular <see cref="Array"/>
        /// index.
        /// </summary>
        /// <param name="array">The one-dimensional <see cref="Array"/> that is the
        /// destination of the elements copied from <see cref="ICollection{T}"/>.
        /// The <see cref="Array"/> must have zero-based indexing.</param>
        /// <param name="arrayIndex">The zero-based index in <paramref name="array"/>
        /// at which copying begins.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="array"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="arrayIndex"/> is less than 0.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="array"/> is multidimensional.-or-
        /// <paramref name="arrayIndex"/> is equal to or greater than the length
        /// of <paramref name="array"/>.-or-The number of elements in the source
        /// <see cref="ICollection{T}"/> is greater than the available space from
        /// <paramref name="arrayIndex"/> to the end of the destination
        /// <paramref name="array"/>./>.
        /// </exception>
        public void CopyTo(ConfiguredEndpoint[] array, int arrayIndex)
        {
            m_endpoints.CopyTo(array, arrayIndex);
        }

        /// <summary>
        /// Gets the number of elements contained in the <see cref="ICollection{T}"/>.
        /// </summary>
        /// <returns>The number of elements contained in the
        /// <see cref="ICollection{T}"/>.</returns>
        public int Count => m_endpoints.Count;

        /// <summary>
        /// Gets a value indicating whether the <see cref="ICollection{T}"/>
        /// is read-only.
        /// </summary>
        /// <returns>true if the <see cref="ICollection{T}"/> is read-only;
        /// otherwise, false.</returns>
        public bool IsReadOnly => false;

        /// <summary>
        /// Returns an enumerator that iterates through the collection.
        /// </summary>
        /// <returns>
        /// A <see cref="IEnumerator{T}"/> that can be used to iterate
        /// through the collection.
        /// </returns>
        public IEnumerator<ConfiguredEndpoint> GetEnumerator()
        {
            return m_endpoints.GetEnumerator();
        }

        /// <summary>
        /// Add the endpoint description to the cache.
        /// </summary>
        public ConfiguredEndpoint Add(EndpointDescription endpoint)
        {
            return Add(endpoint, configuration: null);
        }

        /// <summary>
        /// Add the endpoint description and configuration to the cache.
        /// </summary>
        /// <exception cref="ArgumentException"></exception>
        public ConfiguredEndpoint Add(
            EndpointDescription endpoint,
            EndpointConfiguration? configuration)
        {
            ValidateEndpoint(endpoint);

            foreach (ConfiguredEndpoint item in m_endpoints)
            {
                if (ReferenceEquals(item.Description, endpoint))
                {
                    throw new ArgumentException("Endpoint already exists in the collection.");
                }
            }

            var configuredEndpoint = new ConfiguredEndpoint(this, endpoint, configuration);
            m_endpoints.Add(configuredEndpoint);
            return configuredEndpoint;
        }

        /// <summary>
        /// Adds a previous created endpoint to the collection.
        /// </summary>
        public void Add(ConfiguredEndpoint item)
        {
            Insert(item, -1);
        }

        /// <summary>
        /// Adds a previous created endpoint to the collection.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="endpoint"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        private void Insert(ConfiguredEndpoint endpoint, int index)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            ValidateEndpoint(endpoint.Description);

            // update collection.
            endpoint.Collection?.Remove(endpoint);

            endpoint.Collection = this;

            if (!ReferenceEquals(endpoint.Collection, this))
            {
                throw new ArgumentException("Cannot add an endpoint from another collection.");
            }

            if (m_endpoints.Contains(endpoint))
            {
                throw new ArgumentException("Endpoint already belongs to the collection.");
            }

            if (index < 0)
            {
                m_endpoints.Add(endpoint);
            }
            else
            {
                m_endpoints.Insert(index, endpoint);
            }
        }

        /// <summary>
        /// Removes the configured endpoint.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="item"/> is <c>null</c>.</exception>
        public bool Remove(ConfiguredEndpoint item)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            return m_endpoints.Remove(item);
        }

        /// <summary>
        /// Removes all endpoints for the specified server.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="serverUri"/> is <c>null</c>.</exception>
        public void RemoveServer(string serverUri)
        {
            if (serverUri == null)
            {
                throw new ArgumentNullException(nameof(serverUri));
            }

            foreach (ConfiguredEndpoint endpointToRemove in GetEndpoints(serverUri))
            {
                Remove(endpointToRemove);
            }
        }

        /// <summary>
        /// Updates the server descrption for the endpoints.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="server"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        public void SetApplicationDescription(string serverUri, ApplicationDescription server)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            if (string.IsNullOrEmpty(server.ApplicationUri))
            {
                throw new ArgumentException("A ServerUri must provided.", nameof(server));
            }

            if (server.DiscoveryUrls.Count == 0)
            {
                throw new ArgumentException(
                    "At least one DiscoveryUrl must be provided.",
                    nameof(server));
            }

            // ApplicationUri proven non-null/non-empty by check above.
            List<ConfiguredEndpoint> endpoints = GetEndpoints(server.ApplicationUri!);

            // create a placeholder endpoint for the server description.
            if (endpoints.Count == 0)
            {
                string? endpointUrl = null;

                for (int ii = 0; ii < server.DiscoveryUrls.Count; ii++)
                {
                    if (!string.IsNullOrEmpty(server.DiscoveryUrls[ii]))
                    {
                        endpointUrl = server.DiscoveryUrls[ii];
                        break;
                    }
                }

                if (endpointUrl != null &&
                    Utils.IsUriHttpRelatedScheme(endpointUrl) &&
                    endpointUrl.EndsWith(
                        ConfiguredEndpoint.DiscoverySuffix,
                        StringComparison.OrdinalIgnoreCase))
                {
                    endpointUrl = endpointUrl[..^ConfiguredEndpoint.DiscoverySuffix.Length];
                }

                if (endpointUrl != null)
                {
                    ConfiguredEndpoint endpoint = Create(endpointUrl);
                    endpoint.Description.Server = CoreUtils.Clone(server)!;
                    Add(endpoint);
                }
            }
            // update all endpoints with the same server uri.
            else
            {
                foreach (ConfiguredEndpoint endpointToUpdate in GetEndpoints(serverUri))
                {
                    endpointToUpdate.Description.Server = CoreUtils.Clone(server)!;
                }
            }
        }

        /// <summary>
        /// Creates a new endpoint from a url that is not part of the collection.
        /// </summary>
        /// <remarks>
        /// Call the Add() method to add it to the collection.
        /// </remarks>
        public ConfiguredEndpoint Create(string url)
        {
            // check for security parameters appended to the URL
            string? parameters = null;

            int index = url.IndexOf("- [", StringComparison.Ordinal);

            if (index != -1)
            {
                parameters = url[(index + 3)..];
                url = url[..index].Trim();
            }

            MessageSecurityMode securityMode = MessageSecurityMode.SignAndEncrypt;
            string securityPolicyUri = SecurityPolicies.Basic256Sha256;
            bool useBinaryEncoding = true;

            if (parameters is { Length: > 0 })
            {
                string[] fields = parameters.Split(
                    s_separator,
                    StringSplitOptions.RemoveEmptyEntries);

                try
                {
                    if (fields.Length > 0)
                    {
#if NET8_0_OR_GREATER
                        securityMode = Enum.Parse<MessageSecurityMode>(fields[0], false);
#else
                        securityMode = (MessageSecurityMode)Enum.Parse(
                            typeof(MessageSecurityMode),
                            fields[0],
                            false);
#endif
                    }
                    else
                    {
                        securityMode = MessageSecurityMode.None;
                    }
                }
                catch
                {
                    securityMode = MessageSecurityMode.None;
                }

                try
                {
                    if (fields.Length > 1)
                    {
                        securityPolicyUri = SecurityPolicies.Default.GetUri(fields[1])!;
                    }
                    else
                    {
                        securityPolicyUri = SecurityPolicies.None;
                    }
                }
                catch
                {
                    securityPolicyUri = SecurityPolicies.None;
                }

                try
                {
                    if (fields.Length > 2)
                    {
                        useBinaryEncoding = fields[2] == "Binary";
                    }
                    else
                    {
                        useBinaryEncoding = false;
                    }
                }
                catch
                {
                    useBinaryEncoding = false;
                }
            }

            var uri = new Uri(url);

            var description = new EndpointDescription
            {
                EndpointUrl = uri.ToString(),
                SecurityMode = securityMode,
                SecurityPolicyUri = securityPolicyUri
            };
            description.Server.ApplicationUri = Utils.UpdateInstanceUri(uri.ToString());
            description.Server.ApplicationName = new LocalizedText(uri.AbsolutePath);

            if (description.EndpointUrl.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal))
            {
                description.TransportProfileUri = Profiles.UaTcpTransport;
                description.Server.DiscoveryUrls =
                     description.Server.DiscoveryUrls.AddItem(description.EndpointUrl);
            }
            else if (Utils.IsUriHttpsScheme(description.EndpointUrl))
            {
                description.TransportProfileUri = Profiles.HttpsBinaryTransport;
                description.Server.DiscoveryUrls =
                    description.Server.DiscoveryUrls.AddItem(description.EndpointUrl);
            }
            else if (description.EndpointUrl
                .StartsWith(Utils.UriSchemeOpcWss, StringComparison.Ordinal))
            {
                description.TransportProfileUri = Profiles.UaWssTransport;
                description.Server.DiscoveryUrls =
                    description.Server.DiscoveryUrls.AddItem(description.EndpointUrl);
            }
            else if (description.EndpointUrl
                .StartsWith(Utils.UriSchemeOpcTls, StringComparison.Ordinal))
            {
                description.TransportProfileUri = Profiles.UaTlsTransport;
                description.Server.DiscoveryUrls =
                    description.Server.DiscoveryUrls.AddItem(description.EndpointUrl);
            }

            var endpoint = new ConfiguredEndpoint(this, description, configuration: null);
            endpoint.Configuration!.UseBinaryEncoding = useBinaryEncoding;
            endpoint.UpdateBeforeConnect = true;
            return endpoint;
        }

        /// <summary>
        /// Returns the configured endpoints for the server uri.
        /// </summary>
        public List<ConfiguredEndpoint> GetEndpoints(string serverUri)
        {
            var endpoints = new List<ConfiguredEndpoint>();

            foreach (ConfiguredEndpoint endpoint in m_endpoints)
            {
                if (endpoint.Description.Server.ApplicationUri == serverUri)
                {
                    endpoints.Add(endpoint);
                }
            }

            return endpoints;
        }

        /// <summary>
        /// Returns the servers that are part of the collection.
        /// </summary>
        public ArrayOf<ApplicationDescription> GetServers()
        {
            var servers = new Dictionary<string, ApplicationDescription>();

            foreach (ConfiguredEndpoint endpoint in m_endpoints)
            {
                ApplicationDescription server = endpoint.Description.Server;

                if (!string.IsNullOrEmpty(server.ApplicationUri))
                {
#if NET5_0_OR_GREATER
                    servers.TryAdd(server.ApplicationUri!, server);
#else
                    servers.TryAdd(server.ApplicationUri!, server);
#endif
                }
            }

            return [.. servers.Values];
        }

        /// <summary>
        /// A list of well known urls that can be used for discovery.
        /// </summary>
        public ArrayOf<string> DiscoveryUrls
        {
            get => m_discoveryUrls;
            set => m_discoveryUrls = value.IsNull ? Utils.DiscoveryUrls : value;
        }

        /// <summary>
        /// The default configuration for new ConfiguredEndpoints.
        /// </summary>
        public EndpointConfiguration DefaultConfiguration { get; private set; }

        /// <summary>
        /// Throws exceptions if the endpoint is not valid.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="endpoint"/></exception>
        private static void ValidateEndpoint(EndpointDescription endpoint)
        {
            if (endpoint == null)
            {
                throw new ArgumentException("Endpoint must not be null.");
            }

            if (string.IsNullOrEmpty(endpoint.EndpointUrl))
            {
                throw new ArgumentException("Endpoint must have a valid URL.");
            }

            endpoint.Server ??= new ApplicationDescription
            {
                ApplicationType = ApplicationType.Server
            };

            if (string.IsNullOrEmpty(endpoint.Server.ApplicationUri))
            {
                endpoint.Server.ApplicationUri = endpoint.EndpointUrl;
            }
        }

        private static readonly char[] s_separator = ['-', '[', ':', ']'];
    }

    /// <summary>
    /// Stores the configuration information for an endpoint.
    /// </summary>
    public partial class ConfiguredEndpoint : IFormattable, ICloneable
    {
        /// <summary>
        /// A discovery suffix that may be appended to the discovery url of https endpoints.
        /// </summary>
        public static readonly string DiscoverySuffix = "/discovery";

        internal void SetDescription(EndpointDescription description)
        {
            m_description = description ?? new EndpointDescription();
        }

        /// <summary>
        /// Creates a configured endpoint from the server description.
        /// </summary>
        public ConfiguredEndpoint(
            ApplicationDescription server,
            EndpointConfiguration configuration)
        {
            m_description = new EndpointDescription();
            UpdateBeforeConnect = true;

            m_description.Server = server ?? throw new ArgumentNullException(nameof(server));

            foreach (string discoveryUrl in server.DiscoveryUrls)
            {
                string baseUrl = discoveryUrl;

                if (baseUrl != null &&
                    Utils.IsUriHttpRelatedScheme(baseUrl) &&
                    baseUrl.EndsWith(DiscoverySuffix, StringComparison.Ordinal))
                {
                    baseUrl = baseUrl[..^DiscoverySuffix.Length];
                }

                Uri? url = Utils.ParseUri(baseUrl);

                if (url != null)
                {
                    m_description.EndpointUrl = url.ToString();
                    m_description.SecurityMode = MessageSecurityMode.SignAndEncrypt;
                    m_description.SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
                    m_description.UserIdentityTokens = m_description.UserIdentityTokens
                        .AddItem(new UserTokenPolicy(UserTokenType.Anonymous));

                    if (url.Scheme == Utils.UriSchemeOpcTcp)
                    {
                        m_description.TransportProfileUri = Profiles.UaTcpTransport;
                    }
                    else if (Utils.IsUriHttpsScheme(url.Scheme))
                    {
                        m_description.TransportProfileUri = Profiles.HttpsBinaryTransport;
                    }
                    else if (url.Scheme == Utils.UriSchemeOpcWss)
                    {
                        m_description.TransportProfileUri = Profiles.UaWssTransport;
                    }
                    else if (url.Scheme == Utils.UriSchemeOpcTls)
                    {
                        m_description.TransportProfileUri = Profiles.UaTlsTransport;
                    }

                    break;
                }
            }

            // ensure a default configuration.
            configuration ??= EndpointConfiguration.Create();

            Update(configuration);
        }

        /// <summary>
        /// The default constructor.
        /// </summary>
        public ConfiguredEndpoint(
            ConfiguredEndpointCollection collection,
            EndpointDescription description)
            : this(collection, description, configuration: null)
        {
        }

        /// <summary>
        /// The default constructor.
        /// </summary>
        public ConfiguredEndpoint(
            ConfiguredEndpointCollection? collection,
            EndpointDescription description,
            EndpointConfiguration? configuration)
        {
            m_collection = collection;
            m_description = description ?? throw new ArgumentNullException(nameof(description));
            UpdateBeforeConnect = true;
            AdoptSelectionEndpoints(description);

            // ensure a default configuration.
            if (configuration == null)
            {
                if (collection != null)
                {
                    configuration = collection.DefaultConfiguration;
                }
                else
                {
                    configuration = EndpointConfiguration.Create();
                }
            }

            Update(configuration);
        }

        /// <summary>
        /// Returns the string representation of the object.
        /// </summary>
        public override string ToString()
        {
            return ToString(format: null, formatProvider: null);
        }

        /// <summary>
        /// Returns the string representation of the object.
        /// </summary>
        /// <param name="format">(Unused). Always pass NULL/NOTHING</param>
        /// <param name="formatProvider">(Unused). Always pass NULL/NOTHING</param>
        /// <exception cref="FormatException">Thrown if non-null parameters are used</exception>
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            if (format == null)
            {
                return Utils.Format(
                    "{0} - [{1}:{2}:{3}]",
                    m_description.EndpointUrl!,
                    m_description.SecurityMode,
                    SecurityPolicies.Default.GetDisplayName(m_description.SecurityPolicyUri!)!,
                    m_configuration != null && m_configuration.UseBinaryEncoding
                        ? "Binary"
                        : "XML");
            }

            throw new FormatException(Utils.Format("Invalid format string: '{0}'.", format));
        }

        /// <summary>
        /// Determine if an update of the endpoint from the server is needed.
        /// </summary>
        public bool NeedUpdateFromServer()
        {
            bool hasCertificate = Description.ServerCertificate.Length > 0;
            bool usingUserTokenSecurity =
                (SelectedUserTokenPolicy?.TokenType != UserTokenType.Anonymous) &&
                (SelectedUserTokenPolicy?.SecurityPolicyUri ??
                    SecurityPolicies.None) != SecurityPolicies.None;
            bool usingTransportSecurity = Description.SecurityPolicyUri != SecurityPolicies.None;
            return (usingUserTokenSecurity || usingTransportSecurity) && !hasCertificate;
        }

        /// <summary>
        /// Updates the endpoint description.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> is <c>null</c>.</exception>
        public void Update(ConfiguredEndpoint endpoint)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            m_description = CoreUtils.Clone(endpoint.Description)!;
            m_configuration = CoreUtils.Clone(endpoint.Configuration);

            // normalize transport profile uri.
            if (m_description.TransportProfileUri != null)
            {
                m_description.TransportProfileUri = Profiles.NormalizeUri(
                    m_description.TransportProfileUri);
            }

            UpdateBeforeConnect = endpoint.UpdateBeforeConnect;
            SelectedUserTokenPolicyIndex = endpoint.SelectedUserTokenPolicyIndex;
            BinaryEncodingSupport = endpoint.BinaryEncodingSupport;
            DiscoveryEndpoints = endpoint.DiscoveryEndpoints;
            DiscoveryConfiguration = endpoint.DiscoveryConfiguration;
            DiscoverySecurityPolicyUris = endpoint.DiscoverySecurityPolicyUris;
            UseGetEndpoints2 = endpoint.UseGetEndpoints2;
            m_selectionEndpoints = endpoint.m_selectionEndpoints;
            m_selectionConfiguration = endpoint.m_selectionConfiguration;
            m_selectionSecurityPolicyUris = endpoint.m_selectionSecurityPolicyUris;
            m_checkedApplicationUri = endpoint.m_checkedApplicationUri;

            if (endpoint.UserIdentity != null)
            {
                UserIdentity = CoreUtils.Clone(endpoint.UserIdentity);
            }
        }

        /// <summary>
        /// Updates the endpoint description.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="description"/> is <c>null</c>.</exception>
        public void Update(EndpointDescription description)
        {
            if (description == null)
            {
                throw new ArgumentNullException(nameof(description));
            }

            m_description = CoreUtils.Clone(description)!;

            // normalize transport profile uri.
            if (m_description.TransportProfileUri != null)
            {
                m_description.TransportProfileUri = Profiles.NormalizeUri(
                    m_description.TransportProfileUri);
            }

            // set the proxy url.
            if (m_collection != null &&
                m_description.EndpointUrl != null &&
                m_description.EndpointUrl
                    .StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal))
            {
                m_description.ProxyUrl = m_collection.TcpProxyUrl;
            }
        }

        /// <summary>
        /// Updates the endpoint configuration.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <c>null</c>.</exception>
        public void Update(EndpointConfiguration configuration)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            m_configuration = CoreUtils.Clone(configuration)!;

            BinaryEncodingSupport binaryEncodingSupport = m_description.EncodingSupport;

            // check if the configuration restricts the encoding if the endpoint supports both.
            if (binaryEncodingSupport == BinaryEncodingSupport.Optional)
            {
                binaryEncodingSupport = BinaryEncodingSupport;
            }

            if (binaryEncodingSupport == BinaryEncodingSupport.None)
            {
                m_configuration.UseBinaryEncoding = false;
            }

            if (binaryEncodingSupport == BinaryEncodingSupport.Required)
            {
                m_configuration.UseBinaryEncoding = true;
            }
        }

        /// <summary>
        /// Updates an endpoint with information from the server's discovery endpoint.
        /// </summary>
        public Task UpdateFromServerAsync(
            Uri endpointUrl,
            MessageSecurityMode securityMode,
            string securityPolicyUri,
            ITelemetryContext? telemetry,
            CancellationToken ct = default)
        {
            return UpdateFromServerAsync(
                endpointUrl,
                connection: null,
                securityMode,
                securityPolicyUri,
                telemetry,
                ct);
        }

        /// <summary>
        /// Updates an endpoint with information from the server's discovery endpoint.
        /// </summary>
        public Task UpdateFromServerAsync(
            ITelemetryContext? telemetry,
            CancellationToken ct = default)
        {
            return UpdateFromServerAsync(
                EndpointUrl!,
                m_description.SecurityMode,
                m_description.SecurityPolicyUri!,
                telemetry,
                ct);
        }

        /// <summary>
        /// Updates an endpoint with information from the server's discovery endpoint.
        /// </summary>
        /// <remarks>
        /// The application configuration supplies the certificate validator required by
        /// secure discovery transports such as WSS.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="applicationConfiguration"/> is <c>null</c>.</exception>
        public Task UpdateFromServerAsync(
            ApplicationConfiguration applicationConfiguration,
            ITelemetryContext? telemetry,
            CancellationToken ct = default)
        {
            if (applicationConfiguration == null)
            {
                throw new ArgumentNullException(nameof(applicationConfiguration));
            }

            return UpdateFromServerCoreAsync(
                applicationConfiguration,
                EndpointUrl!,
                connection: null,
                m_description.SecurityMode,
                m_description.SecurityPolicyUri!,
                telemetry,
                ct);
        }

        /// <summary>
        /// Updates an endpoint with information from the server's discovery endpoint.
        /// </summary>
        public Task UpdateFromServerAsync(
            Uri endpointUrl,
            ITransportWaitingConnection? connection,
            MessageSecurityMode securityMode,
            string securityPolicyUri,
            ITelemetryContext? telemetry,
            CancellationToken ct = default)
        {
            return UpdateFromServerCoreAsync(
                applicationConfiguration: null,
                endpointUrl,
                connection,
                securityMode,
                securityPolicyUri,
                telemetry,
                ct);
        }

        private async Task UpdateFromServerCoreAsync(
            ApplicationConfiguration? applicationConfiguration,
            Uri endpointUrl,
            ITransportWaitingConnection? connection,
            MessageSecurityMode securityMode,
            string securityPolicyUri,
            ITelemetryContext? telemetry,
            CancellationToken ct)
        {
            // get a discovery url.
            Uri? discoveryUrl = GetDiscoveryUrl(endpointUrl);

            // create the discovery client.
            DiscoveryClient? client = null;
            try
            {
                if (applicationConfiguration != null)
                {
                    client = await DiscoveryClient.CreateAsync(
                        applicationConfiguration,
                        discoveryUrl,
                        m_configuration,
                        ct: ct).ConfigureAwait(false);
                }
                else if (connection != null)
                {
                    client = await DiscoveryClient.CreateAsync(
                        connection,
                        m_configuration,
                        telemetry,
                        ct: ct).ConfigureAwait(false);
                }
                else
                {
                    client = await DiscoveryClient.CreateAsync(
                        discoveryUrl,
                        m_configuration,
                        telemetry,
                        ct: ct).ConfigureAwait(false);
                }

                // get the endpoints: the configuration returned by GetEndpoints2
                // for the SecurityPolicies the client supports, or the list
                // returned by GetEndpoints.
                bool useGetEndpoints2 = UseGetEndpoints2 ??
                    applicationConfiguration?.ClientConfiguration?.UseGetEndpoints2 ??
                    true;
                ArrayOf<string> securityPolicyUris = GetDiscoverySecurityPolicyUris(
                    applicationConfiguration,
                    securityPolicyUri);

                (ServerEndpointConfiguration? configuration, ArrayOf<EndpointDescription> collection) =
                    await client.DiscoverEndpointsAsync(useGetEndpoints2, securityPolicyUris, ct)
                        .ConfigureAwait(false);

                if (configuration != null)
                {
                    ApplyDiscoveryUpdate(
                        configuration,
                        securityPolicyUris,
                        applicationConfiguration,
                        endpointUrl,
                        discoveryUrl,
                        securityMode,
                        securityPolicyUri);
                }
                else
                {
                    ApplyDiscoveryUpdate(
                        collection,
                        applicationConfiguration,
                        endpointUrl,
                        discoveryUrl,
                        securityMode,
                        securityPolicyUri);
                }
            }

            finally
            {
                if (client != null)
                {
                    try
                    {
                        await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        client.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Updates the endpoint from the endpoints a discovery request returned.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The endpoints differ from the selection, or none matches.
        /// </exception>
        internal void ApplyDiscoveryUpdate(
            ArrayOf<EndpointDescription> collection,
            ApplicationConfiguration? applicationConfiguration,
            Uri endpointUrl,
            Uri? discoveryUrl,
            MessageSecurityMode securityMode,
            string securityPolicyUri)
        {
            ValidateAgainstSelectionEndpoints(collection, default, applicationConfiguration);
            DiscoveryEndpoints = collection;
            DiscoveryConfiguration = null;
            DiscoverySecurityPolicyUris = default;

            // find list of matching endpoints, of the application the selection
            // was checked for (by this or an earlier update).
            ArrayOf<EndpointDescription> matches = MatchEndpoints(
                SelectValidatedApplication(collection, m_checkedApplicationUri),
                endpointUrl,
                securityMode,
                securityPolicyUri,
                m_description.TransportProfileUri);

            // select best match
            EndpointDescription match = SelectBestMatch(matches, discoveryUrl);

            // update the endpoint.
            Update(match);
        }

        /// <summary>
        /// Updates the endpoint from the configuration a GetEndpoints2 request
        /// returned. The configuration is kept as it is: only the endpoints
        /// with the requested security are created from it, to find the address.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The security options differ from the selection, or none matches.
        /// </exception>
        internal void ApplyDiscoveryUpdate(
            ServerEndpointConfiguration configuration,
            ArrayOf<string> discoverySecurityPolicyUris,
            ApplicationConfiguration? applicationConfiguration,
            Uri endpointUrl,
            Uri? discoveryUrl,
            MessageSecurityMode securityMode,
            string securityPolicyUri)
        {
            ValidateAgainstSelectionEndpoints(
                configuration.ToSecurityOptions(discoverySecurityPolicyUris),
                discoverySecurityPolicyUris,
                applicationConfiguration);
            DiscoveryEndpoints = default;
            DiscoveryConfiguration = configuration;
            DiscoverySecurityPolicyUris = discoverySecurityPolicyUris;

            // GetEndpoints2 describes one Server application.
            string? applicationUri = configuration.Server?.ApplicationUri;
            bool sameApplication = string.IsNullOrEmpty(m_checkedApplicationUri) ||
                string.Equals(m_checkedApplicationUri, applicationUri, StringComparison.Ordinal);

            ArrayOf<EndpointDescription> candidates = default;
            if (sameApplication)
            {
                candidates = configuration.ToEndpointDescriptions(new ServerEndpointFilter
                {
                    SecurityPolicyUris = string.IsNullOrEmpty(securityPolicyUri)
                        ? discoverySecurityPolicyUris
                        : [securityPolicyUri],
                    SecurityModes = securityMode == MessageSecurityMode.Invalid
                        ? default
                        : [securityMode]
                });
            }

            if (candidates.IsEmpty && sameApplication && configuration.Endpoints.Count > 0)
            {
                ThrowNoMatchingEndpoint(securityMode, securityPolicyUri);
            }

            ArrayOf<EndpointDescription> matches = MatchEndpoints(
                candidates,
                endpointUrl,
                securityMode,
                securityPolicyUri,
                m_description.TransportProfileUri);

            // the endpoints created from the configuration share its Server.
            matches = matches.ConvertAll(endpoint => CoreUtils.Clone(endpoint)!);

            // select best match
            EndpointDescription match = SelectBestMatch(matches, discoveryUrl);

            // update the endpoint.
            Update(match);
        }

        /// <summary>
        /// Gets the endpoint descriptions returned by the most recent
        /// discovery request used to update this endpoint, if the server
        /// answered with GetEndpoints. Empty if it answered with GetEndpoints2;
        /// see <see cref="DiscoveryConfiguration"/>.
        /// </summary>
        public ArrayOf<EndpointDescription> DiscoveryEndpoints { get; internal set; }

        /// <summary>
        /// Gets the configuration returned by the most recent GetEndpoints2
        /// request used to select or update this endpoint, or <c>null</c> if
        /// the server answered with GetEndpoints; see
        /// <see cref="DiscoveryEndpoints"/>.
        /// </summary>
        /// <remarks>
        /// The session compares the security options of the configuration with
        /// the endpoints returned by CreateSession. Use
        /// <see cref="ServerEndpointConfigurations.ToEndpointDescriptions"/>
        /// with a filter where a list of endpoints is needed.
        /// </remarks>
        public ServerEndpointConfiguration? DiscoveryConfiguration { get; internal set; }

        /// <summary>
        /// Gets the SecurityPolicies <see cref="DiscoveryConfiguration"/> was
        /// requested for: the ones the client supports. Empty for all. The
        /// endpoints returned by CreateSession with another SecurityPolicy are
        /// not compared with the configuration.
        /// </summary>
        public ArrayOf<string> DiscoverySecurityPolicyUris { get; internal set; }

        /// <summary>
        /// Whether a discovery update of this endpoint calls GetEndpoints2
        /// before GetEndpoints. Overrides
        /// <see cref="ClientConfiguration.UseGetEndpoints2"/> if it is set.
        /// </summary>
        public bool? UseGetEndpoints2 { get; set; }

        /// <summary>
        /// Returns a discovery url that can be used to update the endpoint description.
        /// </summary>
        public Uri GetDiscoveryUrl(Uri endpointUrl)
        {
            // update the endpoint description.
            if (endpointUrl != null)
            {
                m_description.EndpointUrl = endpointUrl.ToString();
            }
            else
            {
                endpointUrl = Utils.ParseUri(m_description.EndpointUrl)!;
            }

            // get the know discovery URLs.
            ArrayOf<string> discoveryUrls = m_description.Server?.DiscoveryUrls ?? default;

            // attempt to construct a discovery url by appending 'discovery' to the endpoint.
            if (discoveryUrls.IsEmpty)
            {
                if (Utils.IsUriHttpRelatedScheme(endpointUrl!.Scheme))
                {
                    return new Uri(Utils.Format("{0}{1}", endpointUrl, DiscoverySuffix));
                }

                return endpointUrl!;
            }

            // choose the URL that uses the same protocol if one exists.
            for (int ii = 1; ii < discoveryUrls.Count; ii++)
            {
                if (discoveryUrls[ii].StartsWith(endpointUrl!.Scheme, StringComparison.Ordinal))
                {
                    return Utils.ParseUri(discoveryUrls[ii])!;
                }
            }

            // return the first in the list.
            return Utils.ParseUri(discoveryUrls[0])!;
        }

        /// <summary>
        /// The collection that the endpoint belongs to.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public ConfiguredEndpointCollection? Collection
        {
            get => m_collection;
            internal set => m_collection = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// The URL used to create a sessions.
        /// </summary>
        public Uri? EndpointUrl
        {
            get
            {
                if (string.IsNullOrEmpty(m_description.EndpointUrl))
                {
                    return null;
                }

                return Utils.ParseUri(m_description.EndpointUrl);
            }
            set
            {
                if (value == null)
                {
                    // Preserve legacy behavior: setting EndpointUrl to null assigns
                    // an empty string (Utils.Format("{0}", null) returns string.Empty).
                    m_description.EndpointUrl = string.Empty;
                    return;
                }

                m_description.EndpointUrl = Utils.Format("{0}", value);
            }
        }

        /// <summary>
        /// The user identity to use when connecting to the endpoint.
        /// </summary>
        public UserTokenPolicy? SelectedUserTokenPolicy
        {
            get
            {
                if (m_description != null && !m_description.UserIdentityTokens.IsNull)
                {
                    ArrayOf<UserTokenPolicy> policies = m_description.UserIdentityTokens;

                    if (SelectedUserTokenPolicyIndex >= 0 &&
                        policies.Count > SelectedUserTokenPolicyIndex)
                    {
                        return policies[SelectedUserTokenPolicyIndex];
                    }
                }

                return null;
            }
            set
            {
                if (m_description != null && !m_description.UserIdentityTokens.IsNull)
                {
                    ArrayOf<UserTokenPolicy> policies = m_description.UserIdentityTokens;

                    for (int ii = 0; ii < policies.Count; ii++)
                    {
                        if (ReferenceEquals(policies[ii], value))
                        {
                            SelectedUserTokenPolicyIndex = ii;
                            return;
                        }
                    }
                }

                SelectedUserTokenPolicyIndex = -1;
            }
        }

        /// <summary>
        /// Matches discovery advertisements without weakening the requested transport or message security.
        /// </summary>
        internal static ArrayOf<EndpointDescription> MatchEndpoints(
            ArrayOf<EndpointDescription> collection,
            Uri endpointUrl,
            MessageSecurityMode securityMode,
            string securityPolicyUri,
            string? transportProfileUri)
        {
            if (collection.IsEmpty)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadUnknownResponse,
                    "Server does not have any endpoints defined.");
            }

            // find list of matching endpoints.
            var matches = new List<EndpointDescription>();
            bool requiresHttps = endpointUrl.IsAbsoluteUri && Utils.IsUriHttpsScheme(endpointUrl.Scheme);
            if (requiresHttps)
            {
                var compatibleEndpoints = new List<EndpointDescription>();
                foreach (EndpointDescription description in collection)
                {
                    if (Uri.TryCreate(description.EndpointUrl, UriKind.Absolute, out Uri? candidate) &&
                        Utils.IsUriHttpsScheme(candidate.Scheme) &&
                        (description.TransportProfileUri == Profiles.HttpsBinaryTransport ||
                            description.TransportProfileUri == Profiles.HttpsJsonTransport ||
                            Profiles.IsHttpsOpenApi(description.TransportProfileUri)))
                    {
                        compatibleEndpoints.Add(description);
                    }
                }
                collection = compatibleEndpoints.ToArrayOf();
                if (collection.IsEmpty)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "Discovery did not return a compatible HTTPS endpoint.");
                }
            }

            // first pass - match on the requested security parameters AND
            // the requested transport profile. Profile is honoured so a
            // refresh of an HTTPS / WSS OpenAPI endpoint is preferred
            // over a binary twin that ranks higher on security alone.
            foreach (EndpointDescription description in collection)
            {
                // check for match on security policy.
                if (!string.IsNullOrEmpty(securityPolicyUri) &&
                    securityPolicyUri != description.SecurityPolicyUri)
                {
                    continue;
                }

                // check for match on security mode.
                if (securityMode != MessageSecurityMode.Invalid &&
                    securityMode != description.SecurityMode)
                {
                    continue;
                }

                // check for match on transport profile.
                if (!string.IsNullOrEmpty(transportProfileUri) &&
                    !string.Equals(
                        transportProfileUri,
                        description.TransportProfileUri,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                // add to list of matches.
                matches.Add(description);
            }

            // If the profile-filtered pass yielded no matches but a profile
            // was requested, fall back to a security-only match. Servers
            // that don't advertise the requested profile as a callable
            // endpoint (e.g. discovery-only OpenAPI twins) still let the
            // refresh proceed against the binary equivalent.
            if (matches.Count == 0 && !string.IsNullOrEmpty(transportProfileUri))
            {
                foreach (EndpointDescription description in collection)
                {
                    if (!string.IsNullOrEmpty(securityPolicyUri) &&
                        securityPolicyUri != description.SecurityPolicyUri)
                    {
                        continue;
                    }

                    if (securityMode != MessageSecurityMode.Invalid &&
                        securityMode != description.SecurityMode)
                    {
                        continue;
                    }

                    matches.Add(description);
                }
            }

            // no matches (security parameters may have changed).
            if (matches.Count == 0)
            {
                // if specific security parameters were requested, throw appropriate error
                ThrowNoMatchingEndpoint(securityMode, securityPolicyUri);

                // no specific security parameters were requested, fall back to any endpoint
                matches = collection.ToList();
            }

            // check if list has to be narrowed down further.
            // first narrows down on scheme, then again on ports
            bool checkWithPorts = false;
            while (matches.Count > 1)
            {
                collection = matches;
                matches = [];

                // second pass - match on the url scheme.
                foreach (EndpointDescription description in collection)
                {
                    // parse the endpoint url.
                    Uri? sessionUrl = Utils.ParseUri(description.EndpointUrl);

                    if (sessionUrl == null)
                    {
                        continue;
                    }

                    // check for matching protocol.
                    if (sessionUrl.Scheme != endpointUrl.Scheme)
                    {
                        continue;
                    }

                    // check for matching port.
                    if (checkWithPorts && sessionUrl.Port != endpointUrl.Port)
                    {
                        continue;
                    }

                    matches.Add(description);
                }

                if (checkWithPorts)
                {
                    break;
                }

                checkWithPorts = true;
            }

            // no matches (protocol may not be supported).
            if (matches.Count == 0)
            {
                matches = collection.ToList();
            }

            return matches;
        }

        /// <summary>
        /// Throws the error for a server without an endpoint with the requested
        /// security. Returns if no specific security was requested.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void ThrowNoMatchingEndpoint(
            MessageSecurityMode securityMode,
            string securityPolicyUri)
        {
            bool hasSpecificPolicy = !string.IsNullOrEmpty(securityPolicyUri);
            bool hasSpecificMode = securityMode != MessageSecurityMode.Invalid;

            if (hasSpecificPolicy && hasSpecificMode)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "Server does not support the requested security policy '{0}' and security mode '{1}'.",
                    securityPolicyUri,
                    securityMode);
            }
            else if (hasSpecificPolicy)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "Server does not support the requested security policy '{0}'.",
                    securityPolicyUri);
            }
            else if (hasSpecificMode)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeRejected,
                    "Server does not support the requested security mode '{0}'.",
                    securityMode);
            }
        }

        /// <summary>
        /// Select the best match from a security description.
        /// </summary>
        private static EndpointDescription SelectBestMatch(
            ArrayOf<EndpointDescription> matches,
            Uri? discoveryUrl)
        {
            // choose first in list by default.
            EndpointDescription match = matches[0];

            // check if list has to be narrowed down further.
            if (matches.Count > 1)
            {
                // third pass - match based on security level.
                foreach (EndpointDescription description in matches)
                {
                    if (description.SecurityLevel > match.SecurityLevel)
                    {
                        match = description;
                    }
                }
            }

            // check if the endpoint url matches the endpoint used in the request.
            if (discoveryUrl != null)
            {
                Uri? matchUrl = Utils.ParseUri(match.EndpointUrl);
                if (matchUrl == null ||
                    !string.Equals(
                        discoveryUrl.IdnHost,
                        matchUrl.IdnHost,
                        StringComparison.OrdinalIgnoreCase))
                {
                    var uri = new UriBuilder(matchUrl!)
                    {
                        Host = discoveryUrl.IdnHost,
                        Port = discoveryUrl.Port
                    };
                    match.EndpointUrl = uri.ToString();

                    // need to update the discovery urls.
                    match.Server.DiscoveryUrls = [discoveryUrl.ToString()];
                }
            }

            return match;
        }
    }

    /// <summary>
    /// Source-generated log messages for ConfiguredEndpoints.
    /// </summary>
    internal static partial class ConfiguredEndpointsLog
    {
        [LoggerMessage(EventId = CoreEventIds.ConfiguredEndpoints + 0, Level = LogLevel.Error,
            Message = "Unexpected error loading ConfiguredEndpoints: {Message}")]
        public static partial void ConfiguredEndpointsLogMessage0(
            this ILogger logger,
            [SensitiveText] string message);
    }
}
