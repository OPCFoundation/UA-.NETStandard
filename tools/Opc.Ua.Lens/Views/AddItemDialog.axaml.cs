// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Opc.Ua;
using UaLens.Subscriptions;
using UaLens.ViewModels;

namespace UaLens.Views
{
    /// <summary>
    /// Confirmation dialog for adding the address-space-selected node as a
    /// monitored item.  The validation (Variable / Object-with-EventNotifier)
    /// already happened upstream in <see cref="MainViewModel.UpdateSelectionAsync"/>;
    /// the dialog only collects the sampling interval and turns the chosen
    /// node into a <see cref="MonitoredItemConfig"/>.
    /// </summary>
    internal sealed partial class AddItemDialog : Window
    {
        public AddItemDialog(NodeViewModel node, bool isEvent)
        {
            m_node = node ?? throw new ArgumentNullException(nameof(node));
            m_isEvent = isEvent;
            InitializeComponent();

            this.RequiredControl<TextBlock>("NodeIdLabel").Text = node.NodeId.ToString() ?? string.Empty;
            this.RequiredControl<TextBlock>("ModeLabel").Text = isEvent
                ? $"Event subscription (default EventFilter) — {node.NodeClass}"
                : $"Value subscription — {node.NodeClass}";

            TextBox samplingMs = this.RequiredControl<TextBox>("SamplingMs");
            Button ok = this.RequiredControl<Button>("OkButton");
            Button cancel = this.RequiredControl<Button>("CancelButton");

            TextBlock filterHeader = this.RequiredControl<TextBlock>("FilterHeader");
            TextBlock triggerLabel = this.RequiredControl<TextBlock>("TriggerLabel");
            ComboBox triggerCombo = this.RequiredControl<ComboBox>("TriggerCombo");
            TextBlock deadbandTypeLabel = this.RequiredControl<TextBlock>("DeadbandTypeLabel");
            ComboBox deadbandTypeCombo = this.RequiredControl<ComboBox>("DeadbandTypeCombo");
            TextBlock deadbandValueLabel = this.RequiredControl<TextBlock>("DeadbandValueLabel");
            TextBox deadbandValueBox = this.RequiredControl<TextBox>("DeadbandValueBox");
            TextBlock error = this.RequiredControl<TextBlock>("ValidationError");
            samplingMs.TextChanged += (_, _) => MonitoredItemValidation.ClearError(error, samplingMs);
            deadbandValueBox.TextChanged += (_, _) => MonitoredItemValidation.ClearError(error, deadbandValueBox);

            // The DataChangeFilter is only meaningful for value monitored items.
            // Hide the whole section in event mode so the dialog stays clean.
            bool showFilter = !isEvent;
            filterHeader.IsVisible = showFilter;
            triggerLabel.IsVisible = showFilter;
            triggerCombo.IsVisible = showFilter;
            deadbandTypeLabel.IsVisible = showFilter;
            deadbandTypeCombo.IsVisible = showFilter;
            deadbandValueLabel.IsVisible = showFilter;
            deadbandValueBox.IsVisible = showFilter;

            // Greying-out: the deadband value only matters when the type is non-None.
            deadbandTypeCombo.SelectionChanged += (_, _) =>
            {
                deadbandValueBox.IsEnabled = deadbandTypeCombo.SelectedIndex > 0;
                MonitoredItemValidation.SetDeadbandName(deadbandValueBox, deadbandTypeCombo.SelectedIndex);
                MonitoredItemValidation.ClearError(error, deadbandValueBox);
            };
            MonitoredItemValidation.SetDeadbandName(deadbandValueBox, deadbandTypeCombo.SelectedIndex);

            ok.Click += (_, _) =>
            {
                if (Result is not null)
                {
                    return;
                }
                if (!MonitoredItemValidation.TrySampling(samplingMs.Text, out TimeSpan sampling, out string message))
                {
                    MonitoredItemValidation.ShowError(error, samplingMs, message);
                    return;
                }

                DataChangeFilter? filter = null;
                if (!isEvent)
                {
                    var trigger = (DataChangeTrigger)Math.Max(0, triggerCombo.SelectedIndex);
                    var deadbandType = (DeadbandType)Math.Max(0, deadbandTypeCombo.SelectedIndex);
                    if (!MonitoredItemValidation.TryDeadband(
                        deadbandValueBox.Text, deadbandType, out double deadbandValue, out message))
                    {
                        MonitoredItemValidation.ShowError(error, deadbandValueBox, message);
                        return;
                    }

                    // Only emit a filter when the user picked something other than
                    // the server-default (Trigger=StatusValue, DeadbandType=None).
                    if (trigger != DataChangeTrigger.StatusValue || deadbandType != DeadbandType.None)
                    {
                        filter = new DataChangeFilter
                        {
                            Trigger = trigger,
                            DeadbandType = (uint)deadbandType,
                            DeadbandValue = deadbandValue
                        };
                    }
                }

                Result = new MonitoredItemConfig
                {
                    DisplayName = (m_isEvent ? "event:" : "value:") + m_node.NodeId,
                    NodeId = m_node.NodeId,
                    AttributeId = m_isEvent ? Attributes.EventNotifier : Attributes.Value,
                    SamplingInterval = sampling,
                    QueueSize = m_isEvent ? 100u : 1u,
                    DiscardOldest = true,
                    IsEvent = m_isEvent,
                    MonitoringMode = MonitoringMode.Reporting,
                    DataChangeFilter = filter
                };
                Close(Result);
            };
            cancel.Click += (_, _) => Close(null);
        }

        public MonitoredItemConfig? Result { get; private set; }

        private void InitializeComponent()
        {
            AvaloniaXamlLoader.Load(this);
        }

        private readonly NodeViewModel m_node;
        private readonly bool m_isEvent;
    }
}
