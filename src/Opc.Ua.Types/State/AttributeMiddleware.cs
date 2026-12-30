// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The attribute access a <see cref="AttributeMiddleware"/> sees.
    /// </summary>
    public readonly struct AttributeAccess
    {
        /// <summary>
        /// Creates an access.
        /// </summary>
        public AttributeAccess(
            NodeCallbackContext context,
            NodeState node,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding)
        {
            Context = context;
            Node = node;
            AttributeId = attributeId;
            IndexRange = indexRange;
            DataEncoding = dataEncoding;
        }

        /// <summary>
        /// The context of the operation.
        /// </summary>
        public NodeCallbackContext Context { get; }

        /// <summary>
        /// The node.
        /// </summary>
        public NodeState Node { get; }

        /// <summary>
        /// The attribute id.
        /// </summary>
        public uint AttributeId { get; }

        /// <summary>
        /// The index range, or a null range.
        /// </summary>
        public NumericRange IndexRange { get; }

        /// <summary>
        /// The data encoding of a read, or a null name.
        /// </summary>
        public QualifiedName DataEncoding { get; }
    }

    /// <summary>
    /// A step of the attribute pipeline of a node or a node manager, for concerns that
    /// apply across nodes: validation, range checks, auditing, value conversion,
    /// timestamps.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A middleware has a phase before and a phase after the attribute is accessed,
    /// not a <c>next()</c> continuation, so a node manager can run the phase before for
    /// all operations of a request, read the external value sources of the request in
    /// one batch, and then run the phase after. The phases are synchronous.
    /// </para>
    /// <para>
    /// Node middleware (<see cref="NodeState.UseMiddleware"/>) runs on the asynchronous
    /// attribute API of the node (<see cref="NodeState.ReadAttributeAsync"/> and
    /// <see cref="NodeState.WriteAttributeAsync"/>), which every service uses. Node
    /// manager middleware runs on the service path of the manager, outside the node
    /// middleware: manager before, node before, the access, node after, manager after.
    /// Middleware of the same level runs in the order it was added, the phase after in
    /// the same order.
    /// </para>
    /// </remarks>
    public abstract class AttributeMiddleware
    {
        /// <summary>
        /// Runs before an attribute is read. Returning a result ends the read with it
        /// (the phase after still runs).
        /// </summary>
        /// <param name="access">The access.</param>
        /// <returns><c>null</c> to continue, or the result of the read.</returns>
        public virtual ServiceResult? OnReading(in AttributeAccess access)
        {
            return null;
        }

        /// <summary>
        /// Runs after an attribute was read. May replace the value and the result.
        /// </summary>
        /// <param name="access">The access.</param>
        /// <param name="value">The value read.</param>
        /// <param name="result">The result of the read.</param>
        public virtual void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
        {
        }

        /// <summary>
        /// Runs before an attribute is written. May validate and replace the value.
        /// Returning a bad result rejects the write.
        /// </summary>
        /// <param name="access">The access.</param>
        /// <param name="value">The value to write.</param>
        /// <returns><c>null</c> to continue, or the error.</returns>
        public virtual ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value)
        {
            return null;
        }

        /// <summary>
        /// Runs after an attribute was written or the write was rejected.
        /// </summary>
        /// <param name="access">The access.</param>
        /// <param name="value">The value written.</param>
        /// <param name="result">The result of the write.</param>
        public virtual void OnWritten(in AttributeAccess access, in DataValue value, ServiceResult result)
        {
        }

        /// <summary>
        /// Creates a middleware that validates or converts written values of one
        /// attribute.
        /// </summary>
        /// <param name="attributeId">The attribute.</param>
        /// <param name="validate">Returns a bad result to reject the write.</param>
        public static AttributeMiddleware ValidateWrite(uint attributeId, AttributeWriteValidator validate)
        {
            return new WriteValidator(attributeId, validate ?? throw new ArgumentNullException(nameof(validate)));
        }

        /// <summary>
        /// Creates a middleware that converts values read from one attribute.
        /// </summary>
        /// <param name="attributeId">The attribute.</param>
        /// <param name="transform">Converts the value read.</param>
        public static AttributeMiddleware TransformRead(uint attributeId, AttributeReadTransform transform)
        {
            return new ReadTransform(attributeId, transform ?? throw new ArgumentNullException(nameof(transform)));
        }

        private sealed class WriteValidator : AttributeMiddleware
        {
            public WriteValidator(uint attributeId, AttributeWriteValidator validate)
            {
                m_attributeId = attributeId;
                m_validate = validate;
            }

            public override ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value)
            {
                if (access.AttributeId != m_attributeId)
                {
                    return null;
                }
                ServiceResult? result = m_validate(access, ref value);
                return ServiceResult.IsBad(result) ? result : null;
            }

            private readonly uint m_attributeId;
            private readonly AttributeWriteValidator m_validate;
        }

        private sealed class ReadTransform : AttributeMiddleware
        {
            public ReadTransform(uint attributeId, AttributeReadTransform transform)
            {
                m_attributeId = attributeId;
                m_transform = transform;
            }

            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                if (access.AttributeId == m_attributeId && !ServiceResult.IsBad(result))
                {
                    m_transform(access, ref value);
                }
            }

            private readonly uint m_attributeId;
            private readonly AttributeReadTransform m_transform;
        }
    }

    /// <summary>
    /// Validates or converts a written value.
    /// </summary>
    /// <param name="access">The access.</param>
    /// <param name="value">The value to write; may be replaced.</param>
    /// <returns><c>null</c> or good to accept, a bad result to reject the write.</returns>
    public delegate ServiceResult? AttributeWriteValidator(in AttributeAccess access, ref DataValue value);

    /// <summary>
    /// Converts a value read.
    /// </summary>
    /// <param name="access">The access.</param>
    /// <param name="value">The value read; may be replaced.</param>
    public delegate void AttributeReadTransform(in AttributeAccess access, ref DataValue value);

    /// <summary>
    /// Runs a list of middleware.
    /// </summary>
    public static class AttributeMiddlewarePipeline
    {
        /// <summary>
        /// Runs <see cref="AttributeMiddleware.OnReading"/> of each middleware until one
        /// returns a result.
        /// </summary>
        public static ServiceResult? OnReading(AttributeMiddleware[]? middleware, in AttributeAccess access)
        {
            if (middleware == null)
            {
                return null;
            }
            for (int ii = 0; ii < middleware.Length; ii++)
            {
                ServiceResult? result = middleware[ii].OnReading(access);
                if (result != null)
                {
                    return result;
                }
            }
            return null;
        }

        /// <summary>
        /// Runs <see cref="AttributeMiddleware.OnRead"/> of each middleware.
        /// </summary>
        public static void OnRead(
            AttributeMiddleware[]? middleware,
            in AttributeAccess access,
            ref DataValue value,
            ref ServiceResult result)
        {
            if (middleware == null)
            {
                return;
            }
            for (int ii = 0; ii < middleware.Length; ii++)
            {
                middleware[ii].OnRead(access, ref value, ref result);
            }
        }

        /// <summary>
        /// Runs <see cref="AttributeMiddleware.OnWriting"/> of each middleware until one
        /// rejects the write.
        /// </summary>
        public static ServiceResult? OnWriting(
            AttributeMiddleware[]? middleware,
            in AttributeAccess access,
            ref DataValue value)
        {
            if (middleware == null)
            {
                return null;
            }
            for (int ii = 0; ii < middleware.Length; ii++)
            {
                ServiceResult? result = middleware[ii].OnWriting(access, ref value);
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
            }
            return null;
        }

        /// <summary>
        /// Runs <see cref="AttributeMiddleware.OnWritten"/> of each middleware.
        /// </summary>
        public static void OnWritten(
            AttributeMiddleware[]? middleware,
            in AttributeAccess access,
            in DataValue value,
            ServiceResult result)
        {
            if (middleware == null)
            {
                return;
            }
            for (int ii = 0; ii < middleware.Length; ii++)
            {
                middleware[ii].OnWritten(access, value, result);
            }
        }

        /// <summary>
        /// Returns a copy of <paramref name="middleware"/> with <paramref name="item"/>
        /// appended. The lists are replaced, never changed in place, so a running
        /// operation keeps the list it started with.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="item"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static AttributeMiddleware[] Append(AttributeMiddleware[]? middleware, AttributeMiddleware item)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }
            if (middleware == null || middleware.Length == 0)
            {
                return [item];
            }
            var result = new AttributeMiddleware[middleware.Length + 1];
            Array.Copy(middleware, result, middleware.Length);
            result[middleware.Length] = item;
            return result;
        }
    }
}
