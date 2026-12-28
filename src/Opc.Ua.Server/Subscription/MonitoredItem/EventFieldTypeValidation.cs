// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Checks the select clauses of an event filter against the declarations of the event
    /// fields. <see cref="EventFilter.Validate"/> only knows the type hierarchy, so it cannot
    /// do this.
    /// </summary>
    internal static class EventFieldTypeValidation
    {
        /// <summary>
        /// Rejects the select clauses with an index range whose field is never an array
        /// (Part 4 §7.22.3). The result becomes Bad when no valid select clause is left.
        /// </summary>
        /// <remarks>
        /// Only errors that are true for all possible events are reported: a field that can
        /// be an array, an unknown event type and an unknown browse path are accepted. Clauses
        /// without an index range cost no lookup.
        /// </remarks>
        /// <param name="filter">The validated filter.</param>
        /// <param name="result">The result of <see cref="EventFilter.Validate"/> to extend.</param>
        /// <param name="context">The context to read the type nodes with.</param>
        /// <param name="typeTree">The type hierarchy of the server.</param>
        /// <param name="findNodeAsync">Finds a type node in the address space.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal static async ValueTask RejectIndexRangesOnScalarFieldsAsync(
            EventFilter filter,
            EventFilter.Result result,
            ISystemContext context,
            ITypeTable typeTree,
            Func<NodeId, CancellationToken, ValueTask<NodeState?>> findNodeAsync,
            CancellationToken cancellationToken)
        {
            bool rejected = false;
            for (int ii = 0; ii < filter.SelectClauses.Count; ii++)
            {
                SimpleAttributeOperand clause = filter.SelectClauses[ii];
                if (clause == null ||
                    string.IsNullOrEmpty(clause.IndexRange) ||
                    clause.AttributeId != Attributes.Value ||
                    clause.BrowsePath.IsEmpty ||
                    (result.SelectClauseResults.Count > ii &&
                        ServiceResult.IsBad(result.SelectClauseResults[ii])))
                {
                    continue;
                }

                BaseVariableState? field = await FindFieldDeclarationAsync(
                    clause, context, typeTree, findNodeAsync, cancellationToken).ConfigureAwait(false);
                if (field == null || !IsNeverArray(field, typeTree))
                {
                    continue;
                }

                // the list is empty while all clauses are valid; null stands for a valid clause.
                while (result.SelectClauseResults.Count < filter.SelectClauses.Count)
                {
                    result.SelectClauseResults.Add(null!);
                }
                result.SelectClauseResults[ii] = ServiceResult.Create(
                    StatusCodes.BadTypeMismatch,
                    "The select clause specifies an IndexRange ({0}) but the event field {1} is never an array.",
                    clause.IndexRange!,
                    clause.ToString());
                rejected = true;
            }

            if (rejected && result.SelectClauseResults.TrueForAll(ServiceResult.IsBad))
            {
                result.Status = StatusCodes.BadEventFilterInvalid;
            }
        }

        /// <summary>
        /// Finds the declaration of a field on the event type or the closest supertype.
        /// </summary>
        private static async ValueTask<BaseVariableState?> FindFieldDeclarationAsync(
            SimpleAttributeOperand clause,
            ISystemContext context,
            ITypeTable typeTree,
            Func<NodeId, CancellationToken, ValueTask<NodeState?>> findNodeAsync,
            CancellationToken cancellationToken)
        {
            NodeId typeId = clause.TypeDefinitionId.IsNull
                ? ObjectTypeIds.BaseEventType
                : clause.TypeDefinitionId;

            while (!typeId.IsNull)
            {
                NodeState? type = await findNodeAsync(typeId, cancellationToken).ConfigureAwait(false);
                if (type is not BaseObjectTypeState)
                {
                    return null;
                }
                if (FindDeclaration(type, clause.BrowsePath, context) is { } declaration)
                {
                    return declaration as BaseVariableState;
                }
                typeId = typeTree.FindSuperType(typeId);
            }

            return null;
        }

        /// <summary>
        /// Follows the browse path with the namespace of every name: a child with the same
        /// name in another namespace is another field.
        /// </summary>
        private static NodeState? FindDeclaration(
            NodeState type,
            ArrayOf<QualifiedName> browsePath,
            ISystemContext context)
        {
            NodeState? node = type;
            for (int ii = 0; node != null && ii < browsePath.Count; ii++)
            {
                node = node.FindChildWithQualifiedName(context, browsePath[ii]);
            }
            return node;
        }

        /// <summary>
        /// Returns whether an index range can never apply to the values of the field.
        /// </summary>
        private static bool IsNeverArray(BaseVariableState field, ITypeTable typeTree)
        {
            if (field.ValueRank != ValueRanks.Scalar)
            {
                return false;
            }

            // String and ByteString count as arrays (Part 4 §7.7.4.5). BaseDataType allows
            // both, and nothing is known about a DataType outside of the type hierarchy.
            NodeId dataType = field.DataType;
            if (dataType.IsNull || dataType == DataTypeIds.BaseDataType)
            {
                return false;
            }
            return typeTree.IsTypeOf(dataType, DataTypeIds.BaseDataType) &&
                !typeTree.IsTypeOf(dataType, DataTypeIds.String) &&
                !typeTree.IsTypeOf(dataType, DataTypeIds.ByteString);
        }
    }
}
