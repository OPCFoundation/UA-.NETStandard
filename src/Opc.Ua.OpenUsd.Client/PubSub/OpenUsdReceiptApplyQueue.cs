// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using static Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger;

namespace Opc.Ua.OpenUsd.Client.PubSub
{
    /// <summary>
    /// Hands accepted receipts to one host-owned local edit boundary. The owner serializes calls, Stage
    /// composition changes and authority changes, and supplies a sink that writes within that boundary
    /// rather than deferring the write to another queue. No destination is resolved from the message.
    /// </summary>
    internal sealed class OpenUsdReceiptApplyQueue
    {
        /// <summary>
        /// Binds the queue to one exact local Stage, its sink, and the trusted local target authority.
        /// </summary>
        internal OpenUsdReceiptApplyQueue(
            StageIdentity stage,
            IUsdSink sink,
            Func<TargetRequest, bool> authorizeTarget,
            TimeProvider clock,
            int capacity)
        {
            if (!Uri.IsWellFormedUriString(stage.OriginServerUri, UriKind.Absolute) ||
                stage.StageId.InnerNodeId.IsNull ||
                !Uri.IsWellFormedUriString(stage.StageId.NamespaceUri, UriKind.Absolute) ||
                stage.StageId.ServerIndex != 0)
            {
                throw new ArgumentException(
                    "The local Stage must have an exact origin and qualified ID.", nameof(stage));
            }
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }

            m_stage = stage;
            m_sink = sink.ThrowIfNull(nameof(sink));
            m_authorizeTarget = authorizeTarget.ThrowIfNull(nameof(authorizeTarget));
            m_clock = clock.ThrowIfNull(nameof(clock));
            m_capacity = capacity;
        }

        /// <summary>
        /// Captures the receipt instant before any asynchronous retrieval or validation.
        /// </summary>
        internal long CaptureReceiptTimestamp()
        {
            return m_clock.GetTimestamp();
        }

        /// <summary>
        /// Installs a new, already admitted generation and its exact local targets. The caller must
        /// supply a fresh token for a replacement; this method does not establish WoT or Stage authority.
        /// </summary>
        internal void Install(
            Admission admission,
            string compositionRevision,
            ArrayOf<FieldTarget> targets,
            TimeSpan messageReceiveTimeout,
            int identityCapacity)
        {
            admission = admission.ThrowIfNull(nameof(admission));
            if (m_installed.TryGetValue(admission, out _))
            {
                throw new ArgumentException("A replacement requires a fresh admission token.", nameof(admission));
            }
            if (string.IsNullOrWhiteSpace(compositionRevision))
            {
                throw new ArgumentException("An exact composition revision is required.", nameof(compositionRevision));
            }
            if (targets.Count == 0)
            {
                throw new ArgumentException("At least one admitted target is required.", nameof(targets));
            }

            var mappings = new Dictionary<int, FieldTarget>();
            var attributes = new HashSet<(string Prim, string Attribute)>();
            foreach (FieldTarget target in targets)
            {
                if (!IsValidTarget(target, admission) ||
                    !mappings.TryAdd(target.Ordinal, target) ||
                    !attributes.Add((target.PrimPath, target.Attribute)))
                {
                    throw new ArgumentException("The local target selection is invalid or competing.", nameof(targets));
                }
            }

            var ledger = new OpenUsdReceiveLedger(admission, m_clock, messageReceiveTimeout, identityCapacity);
            m_installed.Add(admission, this);
            m_current = new Generation(admission, ledger, compositionRevision, mappings);
        }

        /// <summary>
        /// Retires the named installation without authoring or removing any opinion.
        /// A stale retirement cannot affect its replacement.
        /// </summary>
        internal bool Retire(Admission admission)
        {
            if (m_current is not { } current || !ReferenceEquals(current.Admission, admission))
            {
                return false;
            }
            m_current = null;
            return true;
        }

        /// <summary>
        /// Accepts the complete message in the receive ledger before queuing any mapped work.
        /// A full destination queue drops the work, not the accepted receipt or native sequence.
        /// No local target lookup or sink write is made here.
        /// </summary>
        internal ReceiveResult Receive(
            Admission? admission,
            in OpenUsdReceiveLedger.Frame frame,
            long receivedTimestamp)
        {
            if (m_current is not { } generation || !ReferenceEquals(generation.Admission, admission))
            {
                return new ReceiveResult(Outcome.NotAdmitted, QueueOutcome.NotAccepted, null);
            }

            Outcome accepted = generation.Ledger.Accept(admission, frame, receivedTimestamp, out Receipt? receipt);
            if (receipt is null)
            {
                return new ReceiveResult(accepted, QueueOutcome.NotAccepted, null);
            }

            foreach (Field field in receipt.EligibleFields)
            {
                if (!generation.Targets.ContainsKey(field.Ordinal))
                {
                    continue;
                }
                if (m_pending.Count == m_capacity)
                {
                    return new ReceiveResult(accepted, QueueOutcome.Full, receipt);
                }
                m_pending.Enqueue((generation, receipt));
                return new ReceiveResult(accepted, QueueOutcome.Queued, receipt);
            }
            return new ReceiveResult(accepted, QueueOutcome.NoEligibleTargets, receipt);
        }

        /// <summary>
        /// Retrieves one queued receipt and applies its independent fields at the owner's serialized edit
        /// boundary. Authorization must verify the exact existing attribute, type, composition, and ownership
        /// against current trusted local state. A deny is per field; an unexpected sink error propagates.
        /// </summary>
        internal ArrayOf<FieldResult> ApplyNextAtEditBoundary()
        {
            if (m_applying)
            {
                throw new InvalidOperationException("The local edit boundary cannot be reentered.");
            }
            if (m_pending.Count == 0)
            {
                return [];
            }

            (Generation generation, Receipt receipt) = m_pending.Dequeue();
            m_applying = true;
            try
            {
                var results = new List<FieldResult>();
                foreach (Field field in receipt.EligibleFields)
                {
                    if (generation.Targets.TryGetValue(field.Ordinal, out FieldTarget target))
                    {
                        FieldOutcome outcome = ApplyField(generation, receipt, target, field.Value);
                        results.Add(new FieldResult(field.Ordinal, outcome));
                    }
                }
                return results;
            }
            finally
            {
                m_applying = false;
            }
        }

        private FieldOutcome ApplyField(
            Generation generation, Receipt receipt, in FieldTarget target, in DataValue value)
        {
            if (!ReferenceEquals(generation, m_current))
            {
                return FieldOutcome.Retired;
            }
            bool cyclic = receipt.Kind != FrameKind.Event;
            if (cyclic && IsExpired(receipt, target.ReceiptTimeout))
            {
                return FieldOutcome.Expired;
            }
            if (cyclic &&
                generation.LastApplied.TryGetValue(target.Ordinal, out long previous) &&
                m_clock.GetElapsedTime(previous, receipt.ReceivedTimestamp) < TimeSpan.Zero)
            {
                return FieldOutcome.Superseded;
            }
            if (!TryConvert(target, value.WrappedValue, out Variant converted))
            {
                return FieldOutcome.ConversionRejected;
            }

            bool authorized = m_authorizeTarget(new TargetRequest(
                generation.Admission, m_stage, generation.CompositionRevision, target));
            if (!ReferenceEquals(generation, m_current))
            {
                return FieldOutcome.Retired;
            }
            if (!authorized)
            {
                return FieldOutcome.NotAuthorized;
            }
            if (cyclic && IsExpired(receipt, target.ReceiptTimeout))
            {
                return FieldOutcome.Expired;
            }

            m_sink.SetAttribute(target.PrimPath, target.Attribute, converted);
            if (cyclic)
            {
                generation.LastApplied[target.Ordinal] = receipt.ReceivedTimestamp;
            }
            return FieldOutcome.Applied;
        }

        private bool IsExpired(Receipt receipt, TimeSpan timeout)
        {
            return m_clock.GetElapsedTime(receipt.ReceivedTimestamp) >= timeout;
        }

        private static bool IsValidTarget(in FieldTarget target, Admission admission)
        {
            return target.Ordinal >= 0 &&
                target.Ordinal < admission.FieldCount &&
                target.PrimPath is { Length: > 1 } &&
                target.PrimPath[0] == '/' &&
                !string.IsNullOrWhiteSpace(target.Attribute) &&
                (admission.Event is null
                    ? target.ReceiptTimeout > TimeSpan.Zero
                    : target.ReceiptTimeout == TimeSpan.Zero) &&
                target.Scale.IsFinite() &&
                target.Offset.IsFinite() &&
                (target.ScalarType is BuiltInType.Float or BuiltInType.Double ||
                    (target.ScalarType == BuiltInType.Boolean && target.Scale == 1 && target.Offset == 0));
        }

        private static bool TryConvert(in FieldTarget target, in Variant raw, out Variant converted)
        {
            converted = default;
            if (!raw.TypeInfo.IsScalar || raw.TypeInfo.BuiltInType != target.ScalarType)
            {
                return false;
            }
            if (target.ScalarType == BuiltInType.Boolean)
            {
                converted = raw;
                return true;
            }
            if (!VariantConversions.TryGetDouble(raw, out double numeric) || !numeric.IsFinite())
            {
                return false;
            }
            bool identity = target.Scale == 1 && target.Offset == 0;
            double result = identity ? numeric : (target.Scale * numeric) + target.Offset;
            if (!result.IsFinite() ||
                (target.ScalarType == BuiltInType.Float && (result > float.MaxValue || result < -float.MaxValue)))
            {
                return false;
            }

            converted = identity
                ? raw
                : target.ScalarType == BuiltInType.Float ? new Variant((float)result) : new Variant(result);
            return true;
        }

        /// <summary>
        /// The exact Stage origin and namespace-qualified identity, not a retrievable locator.
        /// </summary>
        internal readonly record struct StageIdentity(string OriginServerUri, ExpandedNodeId StageId);

        /// <summary>
        /// One selected native field's admitted local attribute and scalar contract.
        /// </summary>
        internal readonly record struct FieldTarget(
            int Ordinal,
            string PrimPath,
            string Attribute,
            BuiltInType ScalarType,
            TimeSpan ReceiptTimeout,
            double Scale = 1,
            double Offset = 0);

        /// <summary>
        /// Exact request for the host to recheck using its current authority, not a grant by itself.
        /// </summary>
        internal readonly record struct TargetRequest(
            Admission Admission, StageIdentity Stage, string CompositionRevision, FieldTarget Target);

        /// <summary>
        /// The upstream outcome and receipt, independent of bounded destination-queue admission.
        /// </summary>
        internal readonly record struct ReceiveResult(Outcome Outcome, QueueOutcome Queue, Receipt? Receipt);

        /// <summary>
        /// Destination-queue disposition.
        /// </summary>
        internal enum QueueOutcome
        {
            NotAccepted,
            NoEligibleTargets,
            Full,
            Queued
        }

        /// <summary>
        /// Local disposition of one eligible mapped field.
        /// </summary>
        internal readonly record struct FieldResult(int Ordinal, FieldOutcome Outcome);

        /// <summary>
        /// The reason a field was written or skipped.
        /// </summary>
        internal enum FieldOutcome
        {
            Applied,
            Retired,
            Expired,
            Superseded,
            NotAuthorized,
            ConversionRejected
        }

        private sealed record Generation(
            Admission Admission,
            OpenUsdReceiveLedger Ledger,
            string CompositionRevision,
            Dictionary<int, FieldTarget> Targets)
        {
            public Dictionary<int, long> LastApplied { get; } = [];
        }

        private readonly StageIdentity m_stage;
        private readonly IUsdSink m_sink;
        private readonly Func<TargetRequest, bool> m_authorizeTarget;
        private readonly TimeProvider m_clock;
        private readonly int m_capacity;
        private readonly Queue<(Generation Generation, Receipt Receipt)> m_pending = [];
        private readonly ConditionalWeakTable<Admission, OpenUsdReceiptApplyQueue> m_installed = new();
        private Generation? m_current;
        private bool m_applying;
    }
}
