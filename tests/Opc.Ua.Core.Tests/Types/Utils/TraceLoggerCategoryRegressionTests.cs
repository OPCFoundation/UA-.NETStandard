// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Types.UtilsTests
{
    [TestFixture]
    [Category("Utils")]
    [NonParallelizable]
    public sealed partial class TraceLoggerCategoryRegressionTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedEventIdsUseLevelRatherThanCategoryBits(bool classOffset)
        {
            string path = Path.Combine(Path.GetTempPath(), "opcua-category-" + Guid.NewGuid().ToString("N") + ".log");
            using var provider = new TraceLoggerProvider();
            int handlerMask = classOffset ? Utils.TraceMasks.Error : Utils.TraceMasks.Information;
            var received = new List<TraceEventArgs>();
            void OnTrace(object? sender, TraceEventArgs args)
            {
                if (args.Format.Contains("generated category 739", StringComparison.Ordinal) &&
                    (args.TraceMask & handlerMask) != 0)
                {
                    received.Add(args);
                }
            }
            provider.SetTraceOutput(Utils.TraceOutput.FileOnly);
            provider.SetTraceMask(handlerMask);
            provider.SetTraceLog(path, deleteExisting: true);
            provider.Tracing.TraceEventHandler += OnTrace;
            try
            {
                ILogger logger = provider.CreateLogger("category-regression");
                if (classOffset)
                {
                    GeneratedClassOffsetError(logger, 739);
                }
                else
                {
                    GeneratedSecurityBitInformation(logger, 739);
                }

                Assert.That(received, Has.Count.EqualTo(1));
                Assert.That(received[0].TraceMask, Is.EqualTo(handlerMask));
                Assert.That(File.ReadAllText(path), Does.Contain("generated category 739"));
            }
            finally
            {
                provider.Tracing.TraceEventHandler -= OnTrace;
                provider.SetTraceLog(string.Empty, deleteExisting: false);
                File.Delete(path);
            }
        }

        [TestCase(Utils.TraceMasks.ServiceDetail, "ServiceDetail")]
        [TestCase(Utils.TraceMasks.Security, "Security")]
        [TestCase(Utils.TraceMasks.Error, "Error")]
        [TestCase(Utils.TraceMasks.Information, "Information")]
        [TestCase(Utils.TraceMasks.StackTrace, "StackTrace")]
        [TestCase(Utils.TraceMasks.Service, "Service")]
        [TestCase(Utils.TraceMasks.Operation, "Operation")]
        [TestCase(Utils.TraceMasks.OperationDetail, "OperationDetail")]
        [TestCase(Utils.TraceMasks.StartStop, "StartStop")]
        [TestCase(Utils.TraceMasks.ExternalSystem, "ExternalSystem")]
        [TestCase(Utils.TraceMasks.None, "None")]
        [TestCase(Utils.TraceMasks.All, "All")]
        public void NamedLegacyCategoryOverridesTheLogLevel(int traceMask, string category)
        {
            Assert.That(
                TraceLoggerProvider.GetTraceMask(new EventId(traceMask, category), LogLevel.Information),
                Is.EqualTo(traceMask));
        }

        [TestCase(Utils.TraceMasks.Security, null)]
        [TestCase(Utils.TraceMasks.Security, "GeneratedInformation")]
        [TestCase(Utils.TraceMasks.ServiceDetail, "Security")]
        [TestCase(CoreEventIds.TcpServerChannel + 18, "ServiceDetail")]
        [TestCase(-1, "ServiceDetail")]
        public void NumericEventIdsWithoutMatchingLegacyCategoryUseLogLevel(int eventId, string? name)
        {
            Assert.That(
                TraceLoggerProvider.GetTraceMask(new EventId(eventId, name), LogLevel.Information),
                Is.EqualTo(Utils.TraceMasks.Information));
        }

        [LoggerMessage(EventId = Utils.TraceMasks.Security, Level = LogLevel.Information,
            Message = "generated category {Value}")]
        private static partial void GeneratedSecurityBitInformation(ILogger logger, int value);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 18, Level = LogLevel.Error,
            Message = "generated category {Value}")]
        private static partial void GeneratedClassOffsetError(ILogger logger, int value);
    }
}
