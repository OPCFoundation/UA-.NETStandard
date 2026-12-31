// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
#if NETFRAMEWORK
using MQTTnet.Adapter;
using MQTTnet.Client;
#endif
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Mqtt
{
    /// <summary>
    /// Executes MQTT WoT binding forms compiled by the
    /// <see cref="MqttBindingPlanner"/> by opening a per-form MQTT connection using
    /// the repository's MQTTnet infrastructure.
    /// </summary>
    public sealed class MqttWotBindingExecutor : IWotBindingExecutor
    {
        /// <summary>
        /// Initializes a new MQTT executor.
        /// </summary>
        public MqttWotBindingExecutor(MqttWotBindingOptions? options = null)
        {
            m_options = options ?? new MqttWotBindingOptions();
        }

        /// <inheritdoc/>
        public WotBindingIdentity Identity { get; } =
            new WotBindingIdentity("w3c.mqtt", "1.0-ed", MqttBindingPlanner.BindingUri, "W3C WoT MQTT Executor");

        /// <inheritdoc/>
        public bool CanExecute(WotCompiledForm form)
        {
            return form is not null &&
                string.Equals(form.Binding.Id, Identity.Id, StringComparison.Ordinal) &&
                !form.Addressing.Metadata.ContainsKey("pubsub");
        }

        /// <inheritdoc/>
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The client is owned by the returned channel, which disposes it.")]
        public async ValueTask<IWotBindingChannel> ActivateAsync(
            WotCompiledForm form, WotExecutorContext context, CancellationToken cancellationToken = default)
        {
            if (form is null)
            {
                throw new ArgumentNullException(nameof(form));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (!CanExecute(form))
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported, "Expected a raw MQTT payload form.");
            }
            string suffix = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            string clientId = $"{m_options.ClientIdPrefix}-{suffix[..12]}";
            // Resolve credentials and trust before creating the client.
            MqttWotConnection.MqttWotConnectPlan plan = await MqttWotConnection
                .PrepareAsync(form, context, m_options, clientId, cancellationToken).ConfigureAwait(false);
#if NETFRAMEWORK
            IMqttClient client = m_options.ClientFactory?.Invoke() ?? new MqttFactory().CreateMqttClient();
#else
            IMqttClient client = m_options.ClientFactory?.Invoke() ?? new MqttClientFactory().CreateMqttClient();
#endif
            try
            {
                MqttClientConnectResult result = await client.ConnectAsync(plan.Options, cancellationToken)
                    .ConfigureAwait(false);
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                {
                    throw RefusedConnection(result.ResultCode);
                }
            }
#if NETFRAMEWORK
            catch (MqttConnectingFailedException exception) when (exception.Result is not null)
            {
                client.Dispose();
                throw RefusedConnection(exception.ResultCode);
            }
#endif
            catch
            {
                client.Dispose();
                throw;
            }
            return new MqttWotBindingChannel(client, form, context, m_options);
        }

        private static ServiceResultException RefusedConnection(MqttClientConnectResultCode code)
        {
            StatusCode status = code is MqttClientConnectResultCode.NotAuthorized or
                MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.Banned
                ? StatusCodes.BadUserAccessDenied
                : StatusCodes.BadCommunicationError;
            return new ServiceResultException(status, $"The MQTT broker refused the connection ({code}).");
        }

        private readonly MqttWotBindingOptions m_options;
    }
}
