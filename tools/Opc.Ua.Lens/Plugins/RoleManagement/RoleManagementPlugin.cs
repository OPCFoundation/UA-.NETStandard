// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Client.Roles;
using UaLens.ViewModels;

namespace UaLens.Plugins.RoleManagement
{
    /// <summary>
    /// Tab-hosted role-management plug-in.  Wraps
    /// <see cref="RoleManagementClient"/> to surface the connected server's
    /// <c>RoleSet</c> in a workbench tab:
    /// <list type="bullet">
    ///   <item>Left pane — list of roles exposed by the server.</item>
    ///   <item>Right pane — tabbed detail panel showing the selected role's
    ///   identity mappings, applications, endpoints, and custom-config flag,
    ///   each editable via per-tab buttons and modal dialogs.</item>
    /// </list>
    /// The plug-in is connect-aware: it observes
    /// <see cref="UaLens.Connection.ConnectionService.StateChanged"/> and
    /// auto-refreshes the role list once a live session is available.  All
    /// mutator operations require the calling session to hold the
    /// <c>SecurityAdmin</c> role and use a SignAndEncrypt secure channel —
    /// failures surface as a status-line error rather than crashing the tab.
    /// </summary>
    internal sealed partial class RoleManagementPlugin : ObservableObject, IPlugin
    {
        private static int s_nextNumber;

        private readonly PluginHost m_host;
        private readonly ILogger m_log;
        private RoleManagementView? m_view;

        [ObservableProperty]
        private string m_title;

        [ObservableProperty]
        private bool m_isRenaming;

        [ObservableProperty]
        private string m_status = "● Not connected";

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(RemoveRoleCommand))]
        [NotifyCanExecuteChangedFor(nameof(AddIdentityCommand))]
        [NotifyCanExecuteChangedFor(nameof(AddApplicationCommand))]
        [NotifyCanExecuteChangedFor(nameof(AddEndpointCommand))]
        [NotifyCanExecuteChangedFor(nameof(ToggleApplicationsExcludeCommand))]
        [NotifyCanExecuteChangedFor(nameof(ToggleEndpointsExcludeCommand))]
        private RoleVm? m_selectedRole;

        /// <summary>
        /// Roles loaded from the server (left pane).
        /// </summary>
        public ObservableCollection<RoleVm> Roles { get; } = new();

        /// <summary>
        /// True when the host has a live session we can call against.
        /// </summary>
        public bool IsConnected => m_host.Connection.CurrentSession is { Connected: true };

        /// <summary>
        /// True when a role row is currently selected.
        /// </summary>
        public bool HasSelectedRole => SelectedRole is not null;

        public RoleManagementPlugin(PluginHost host)
        {
            m_host = host ?? throw new ArgumentNullException(nameof(host));
            m_log = host.Log;
            int n = Interlocked.Increment(ref s_nextNumber);
            m_title = string.Create(CultureInfo.InvariantCulture, $"Role Management {n}");

            // Session-dependent initialization runs in OnConnectionStateChangedAsync,
            // which the workspace delivers on open and on every connection transition.
            // The document owns no fire-and-forget work in its constructor.
            UpdateStatus();
        }

        public PluginKind Kind => PluginKind.RoleManagement;

        Control? IPlugin.View => m_view ??= new RoleManagementView { DataContext = this };

        Control? IPlugin.HeaderToolbar => null;

        public bool SupportsDuplicate => false;

        public void OnActivated() { }
        public void OnDeactivated() { }

        public IReadOnlyList<MenuItem> ContributeMenuItems()
        {
            return [
                CreateMenuItem("_Refresh", RefreshCommand),
                CreateMenuItem("_Add Role…", AddRoleCommand),
                CreateMenuItem("Re_move Role", RemoveRoleCommand),
                CreateMenuItem("Add _Identity…", AddIdentityCommand),
                CreateMenuItem("Add A_pplication…", AddApplicationCommand),
                CreateMenuItem("Add _Endpoint…", AddEndpointCommand)
            ];
        }

        private static MenuItem CreateMenuItem(string header, System.Windows.Input.ICommand cmd)
        {
            return new() { Header = header, Command = cmd };
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Refreshes or clears roles when the host connection state changes. The
        /// workspace awaits this on open and on every transition, and cancels it on
        /// disconnect or close, so no fire-and-forget dispatch is required here.
        /// </summary>
        public async Task OnConnectionStateChangedAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OnPropertyChanged(nameof(IsConnected));
            UpdateStatus();
            if (IsConnected && Roles.Count == 0)
            {
                await RefreshAsync().ConfigureAwait(true);
            }
            else if (!IsConnected)
            {
                Roles.Clear();
                SelectedRole = null;
            }
        }

        partial void OnSelectedRoleChanged(RoleVm? value)
        {
            OnPropertyChanged(nameof(HasSelectedRole));
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (!IsConnected)
            {
                Status = "● Not connected";
                return;
            }
            string sel = SelectedRole is { } r
                ? string.Format(CultureInfo.InvariantCulture, " · selected: {0}", r.DisplayName)
                : string.Empty;
            Status = string.Format(CultureInfo.InvariantCulture,
                "● {0} role(s){1}", Roles.Count, sel);
        }

        private bool TryGetClient(out RoleManagementClient? client)
        {
            if (m_host.Connection.CurrentSession is not { Connected: true } session)
            {
                client = null;
                Status = "● Not connected";
                return false;
            }
            client = new RoleManagementClient(session);
            return true;
        }

        /// <summary>
        /// Refresh the role list from the server.
        /// </summary>
        [RelayCommand]
        public async Task RefreshAsync()
        {
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            try
            {
                IReadOnlyList<RoleInfo> roles = await client
                    .ListRolesAsync()
                    .ConfigureAwait(true);
                NodeId prev = SelectedRole?.RoleId ?? NodeId.Null;
                SelectedRole = null;
                Roles.Clear();
                foreach (RoleInfo info in roles)
                {
                    Roles.Add(new RoleVm(info));
                }
                // Re-select previously selected role by NodeId, if it still exists.
                if (!prev.IsNull)
                {
                    foreach (RoleVm vm in Roles)
                    {
                        if (vm.RoleId.Equals(prev))
                        {
                            SelectedRole = vm;
                            break;
                        }
                    }
                }
                UpdateStatus();
            }
            catch (Exception ex)
            {
                m_log.RoleListRolesFailed(ex, Title);
                Status = $"● List roles failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Prompt the user for a role name + namespace and add it.
        /// </summary>
        [RelayCommand]
        public async Task AddRoleAsync()
        {
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }

            AddRoleDialog.Result? result;
            try
            {
                var dlg = new AddRoleDialog();
                result = await dlg.ShowDialog<AddRoleDialog.Result?>(owner).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Status = $"● Add role dialog failed: {ex.Message}";
                m_log.RoleAddDialogFailed(ex, Title);
                return;
            }
            if (result is null)
            {
                return;
            }

            try
            {
                NodeId id = await client
                    .AddRoleAsync(result.Name, result.NamespaceUri)
                    .ConfigureAwait(true);
                m_log.RoleAdded(Title, result.Name, id);
                await RefreshAsync().ConfigureAwait(true);
                Status = $"● Added role {result.Name}.";
            }
            catch (Exception ex)
            {
                m_log.RoleAddFailed(ex, Title, result.Name);
                Status = $"● Add role failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Remove the selected role after a confirmation prompt.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task RemoveRoleAsync(RoleVm? r)
        {
            RoleVm? role = r ?? SelectedRole;
            if (role is null)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }

            bool? confirmed;
            try
            {
                var confirm = new ConfirmDialog(
                    "Remove role",
                    string.Format(CultureInfo.InvariantCulture,
                        "Remove role '{0}'?\nThis cannot be undone.", role.DisplayName),
                    okText: "Remove");
                confirmed = await confirm.ShowDialog<bool?>(owner).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Status = $"● Confirm dialog failed: {ex.Message}";
                return;
            }
            if (confirmed is not true)
            {
                return;
            }

            try
            {
                await client.RemoveRoleAsync(role.RoleId).ConfigureAwait(true);
                m_log.RoleRemoved(Title, role.DisplayName, role.RoleId);
                await RefreshAsync().ConfigureAwait(true);
                Status = $"● Removed role {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleRemoveFailed(ex, Title, role.DisplayName);
                Status = $"● Remove role failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Show <see cref="AddIdentityDialog"/> and add the chosen mapping to the selected role.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task AddIdentityAsync()
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }

            IdentityMappingRuleType? rule;
            try
            {
                var dlg = new AddIdentityDialog();
                rule = await dlg.ShowDialog<IdentityMappingRuleType?>(owner).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Status = $"● Add identity dialog failed: {ex.Message}";
                return;
            }
            if (rule is null)
            {
                return;
            }

            try
            {
                await client.AddIdentityAsync(role.RoleId, rule).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Added identity {rule.CriteriaType} → {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleAddIdentityFailed(ex, Title);
                Status = $"● Add identity failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Remove a specific identity mapping from the selected role.
        /// </summary>
        [RelayCommand]
        public async Task RemoveIdentityAsync(IdentityMappingRuleType? r)
        {
            RoleVm? role = SelectedRole;
            if (role is null || r is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            try
            {
                await client.RemoveIdentityAsync(role.RoleId, r).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Removed identity {r.CriteriaType} from {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleRemoveIdentityFailed(ex, Title);
                Status = $"● Remove identity failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Prompt for an ApplicationUri and add it to the selected role.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task AddApplicationAsync()
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }

            string? appUri;
            try
            {
                var dlg = new AddApplicationUriDialog();
                appUri = await dlg.ShowDialog<string?>(owner).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Status = $"● Add application dialog failed: {ex.Message}";
                return;
            }
            if (string.IsNullOrWhiteSpace(appUri))
            {
                return;
            }

            try
            {
                await client.AddApplicationAsync(role.RoleId, appUri).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Added application {appUri} → {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleAddApplicationFailed(ex, Title);
                Status = $"● Add application failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Remove a specific ApplicationUri from the selected role.
        /// </summary>
        [RelayCommand]
        public async Task RemoveApplicationAsync(string? appUri)
        {
            RoleVm? role = SelectedRole;
            if (role is null || string.IsNullOrEmpty(appUri))
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            try
            {
                await client.RemoveApplicationAsync(role.RoleId, appUri).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Removed application {appUri} from {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleRemoveApplicationFailed(ex, Title);
                Status = $"● Remove application failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Flip the <c>ApplicationsExclude</c> flag on the selected role.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task ToggleApplicationsExcludeAsync()
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            bool target = !role.ApplicationsExclude;
            try
            {
                await client.SetApplicationsExcludeAsync(role.RoleId, target).ConfigureAwait(true);
                role.ApplicationsExclude = target;
                Status = $"● ApplicationsExclude = {target} on {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleSetApplicationsExcludeFailed(ex, Title);
                Status = $"● SetApplicationsExclude failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Show <see cref="AddEndpointDialog"/> and add the chosen endpoint to the selected role.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task AddEndpointAsync()
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }

            EndpointType? endpoint;
            try
            {
                var dlg = new AddEndpointDialog();
                endpoint = await dlg.ShowDialog<EndpointType?>(owner).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Status = $"● Add endpoint dialog failed: {ex.Message}";
                return;
            }
            if (endpoint is null)
            {
                return;
            }

            try
            {
                await client.AddEndpointAsync(role.RoleId, endpoint).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Added endpoint {endpoint.EndpointUrl} → {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleAddEndpointFailed(ex, Title);
                Status = $"● Add endpoint failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Remove a specific endpoint from the selected role.
        /// </summary>
        [RelayCommand]
        public async Task RemoveEndpointAsync(EndpointType? ep)
        {
            RoleVm? role = SelectedRole;
            if (role is null || ep is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            try
            {
                await client.RemoveEndpointAsync(role.RoleId, ep).ConfigureAwait(true);
                await RefreshSelectedRoleAsync(client, role).ConfigureAwait(true);
                Status = $"● Removed endpoint {ep.EndpointUrl} from {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleRemoveEndpointFailed(ex, Title);
                Status = $"● Remove endpoint failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Flip the <c>EndpointsExclude</c> flag on the selected role.
        /// </summary>
        [RelayCommand(CanExecute = nameof(HasSelectedRole))]
        public async Task ToggleEndpointsExcludeAsync()
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            bool target = !role.EndpointsExclude;
            try
            {
                await client.SetEndpointsExcludeAsync(role.RoleId, target).ConfigureAwait(true);
                role.EndpointsExclude = target;
                Status = $"● EndpointsExclude = {target} on {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleSetEndpointsExcludeFailed(ex, Title);
                Status = $"● SetEndpointsExclude failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Set the <c>CustomConfiguration</c> flag from the view-model state.
        /// </summary>
        [RelayCommand]
        public async Task SetCustomConfigurationAsync(bool value)
        {
            RoleVm? role = SelectedRole;
            if (role is null)
            {
                return;
            }
            if (!TryGetClient(out RoleManagementClient? client) || client is null)
            {
                return;
            }
            try
            {
                await client.SetCustomConfigurationAsync(role.RoleId, value).ConfigureAwait(true);
                role.CustomConfiguration = value;
                Status = $"● CustomConfiguration = {value} on {role.DisplayName}.";
            }
            catch (Exception ex)
            {
                m_log.RoleSetCustomConfigurationFailed(ex, Title);
                Status = $"● SetCustomConfiguration failed: {ex.Message}";
            }
        }

        private static async Task RefreshSelectedRoleAsync(RoleManagementClient client, RoleVm role)
        {
            RoleInfo info = await client.ReadRoleAsync(role.RoleId).ConfigureAwait(true);
            role.UpdateFrom(info);
        }

        private static Window? GetOwnerWindow()
        {
            if (Avalonia.Application.Current?.ApplicationLifetime
                is IClassicDesktopStyleApplicationLifetime desk)
            {
                return desk.MainWindow;
            }
            return null;
        }
    }
}
