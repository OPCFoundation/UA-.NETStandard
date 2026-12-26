// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Gds.Server.Diagnostics;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// The import of Servers registered with LocalDiscoveryServers.
    /// </summary>
    public partial class ApplicationsNodeManager
    {
        /// <summary>
        /// The LocalDiscoveryServers the GDS reads, or <c>null</c> to read none.
        /// Initialized from <see cref="GlobalDiscoveryServerConfiguration.LdsImport"/>;
        /// takes effect when the server becomes ready. Not used when
        /// <see cref="LdsRegistrationImporter"/> is set.
        /// </summary>
        public LdsImportConfiguration? LdsImport { get; set; }

        /// <summary>
        /// Imports Servers from LocalDiscoveryServers and holds those that wait
        /// for approval; <c>null</c> while the import is not configured. An
        /// importer assigned before the server is ready stays owned by the caller
        /// and must use the applications database of the GDS.
        /// </summary>
        public LdsRegistrationImporter? LdsRegistrationImporter { get; set; }

        /// <summary>
        /// Starts the import. A failure must not stop the GDS.
        /// </summary>
        private void InitializeLdsImport()
        {
            try
            {
                if (LdsRegistrationImporter == null)
                {
                    if (LdsImport?.IsEnabled != true)
                    {
                        return;
                    }
                    m_ownedLdsImporter = new LdsRegistrationImporter(LdsImport, m_database, Server.Telemetry);
                    LdsRegistrationImporter = m_ownedLdsImporter;
                }
                LdsRegistrationImporter.Reader ??= new LdsRegistrationReader(m_configuration);
                LdsRegistrationImporter.RecordChanged = OnLdsRegistrationImportedAsync;
                LdsRegistrationImporter.Start(() => Server.IsRunning);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.ImportNotStarted(ex);
            }
        }

        /// <summary>
        /// Does what RegisterApplication does after the record was added.
        /// </summary>
        private async ValueTask OnLdsRegistrationImportedAsync(
            ApplicationRecordDataType application,
            CancellationToken cancellationToken)
        {
            Server.ReportApplicationRegistrationChangedAuditEvent(
                Server.DefaultSystemContext,
                m_directoryId,
                null!,
                [Variant.FromStructure(application), application.ApplicationId],
                m_logger);
            if (IsAliasNameSource(application))
            {
                await OnAliasNameSourceRegisteredAsync(application.ApplicationId, application, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (m_aliasAggregator != null)
            {
                // An update can remove the ALIAS capability; this only removes
                // the AliasNames and does not contact the Server.
                await RefreshAliasNameSourceInBackground(application.ApplicationId).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Stops the import before the resources it uses are released.
        /// </summary>
        private async ValueTask StopLdsImportAsync()
        {
            if (LdsRegistrationImporter is { } importer)
            {
                await importer.StopAsync().ConfigureAwait(false);
                importer.RecordChanged = null;
            }
            m_ownedLdsImporter?.Dispose();
            m_ownedLdsImporter = null;
        }

        private LdsRegistrationImporter? m_ownedLdsImporter;
    }
}
