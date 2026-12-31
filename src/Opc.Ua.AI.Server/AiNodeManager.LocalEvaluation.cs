// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua.AI.Inference;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// Validates the native placeholder and local report before binding the Dataset.
        /// </summary>
        private ArrayOf<AILocalEvaluationPublication.Run> PrepareLocalEvaluations()
        {
            if (m_evaluationPublication is not { } publication)
            {
                return ArrayOf<AILocalEvaluationPublication.Run>.Empty;
            }

            ModelState model = m_primaryModel!;
            if (FindChildDeclaration(model, new QualifiedName("<EvaluationRun>", NamespaceIndex)) is not
                BaseObjectState placeholder ||
                placeholder.ReferenceTypeId != Ua.ReferenceTypeIds.HasComponent ||
                placeholder.ModellingRuleId != Ua.ObjectIds.ModellingRule_OptionalPlaceholder ||
                placeholder.TypeDefinitionId != RefType(ObjectTypeIds.EvaluationRunType))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The active AI model does not declare the EvaluationRun optional placeholder.");
            }

            ByteString digest = Child<PropertyState<ByteString>>(model, BrowseNames.Digest).Value;
            if (m_definition.Primary.Options.Site != InferenceSite.OnServer ||
                digest.Length != 32 ||
                !string.Equals(Child<PropertyState<string>>(model, BrowseNames.DigestAlgorithm).Value,
                    "SHA-256", StringComparison.OrdinalIgnoreCase))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "Local evaluation requires a configured on-server primary Model with a SHA-256 digest.");
            }

            return publication.ReadRuns(m_localDataset, Child<PropertyState<string>>(model, BrowseNames.ModelId).Value,
                Child<PropertyState<string>>(model, BrowseNames.Version).Value, digest);
        }

        /// <summary>
        /// Adds real EvaluationRun instances to the configured Model before the root is indexed.
        /// </summary>
        private void BuildLocalEvaluations(ArrayOf<AILocalEvaluationPublication.Run> runs, DatasetState? dataset)
        {
            if (runs.Count == 0)
            {
                return;
            }

            ModelState model = m_primaryModel!;
            if (dataset is null)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "Local evaluation requires a bound local Dataset.");
            }
            AILocalDatasetPublication publication = m_localDataset!;
            FolderState folder = Child<FolderState>(m_root!, BrowseNames.Evaluations);
            ProtectLocalPublicationNode(dataset, folder, publication);
            NodeId evaluatedBy = RefType(ReferenceTypeIds.EvaluatedBy);
            for (int i = 0; i < runs.Count; i++)
            {
                AILocalEvaluationPublication.Run source = runs[i];
                var run = new EvaluationRunState(null);
                var name = new QualifiedName(FormattableString.Invariant($"EvaluationRun{i + 1}"), NamespaceIndex);
                run.Create(SystemContext, NewLocalDatasetNodeId(), name, new LocalizedText(name.Name), false);
                run.ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent;

                Child<PropertyState<string>>(run, BrowseNames.RunId).Value = source.Id;
                Child<PropertyState<NodeId>>(run, BrowseNames.EvaluatedModel).Value = model.NodeId;
                Child<PropertyState<NodeId>>(run, BrowseNames.Dataset).Value = dataset.NodeId;
                Child<PropertyState<DateTimeUtc>>(run, BrowseNames.CompletedAt).Value = source.CompletedAt;
                Child<PropertyState<ArrayOf<EvaluationMetricDataType>>>(run, BrowseNames.Metrics).Value =
                    source.Metrics;
                Child<PropertyState<bool>>(run, BrowseNames.Passed).Value = source.Passed;

                var properties = new List<BaseInstanceState>();
                run.GetChildren(SystemContext, properties);
                foreach (BaseInstanceState property in properties)
                {
                    property.NodeId = NewLocalDatasetNodeId();
                    ProtectLocalPublicationNode(dataset, property, publication);
                }
                ProtectLocalPublicationNode(dataset, run, publication);
                model.AddChild(run);
                model.AddReference(evaluatedBy, false, run.NodeId);
                run.AddReference(evaluatedBy, true, model.NodeId);
                folder.AddReference(Ua.ReferenceTypeIds.Organizes, false, run.NodeId);
                run.AddReference(Ua.ReferenceTypeIds.Organizes, true, folder.NodeId);
            }
        }

        private readonly AILocalEvaluationPublication? m_evaluationPublication;
    }
}
