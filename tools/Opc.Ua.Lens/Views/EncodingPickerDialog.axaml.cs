// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using UaLens.Connection;

namespace UaLens.Views
{
    /// <summary>
    /// Three-radio dialog returning the chosen <see cref="EncodingFormat"/>
    /// (or null on cancel).  Used by every encode / decode flow so the user
    /// can pick whether the file uses Binary, XML or JSON.
    /// </summary>
    internal sealed partial class EncodingPickerDialog : Window
    {
        public EncodingFormat? Result { get; private set; }

        public EncodingPickerDialog(EncodingFormat? initial = null)
        {
            InitializeComponent();
            RadioButton binary = this.RequiredControl<RadioButton>("BinaryRadio");
            RadioButton xml = this.RequiredControl<RadioButton>("XmlRadio");
            RadioButton json = this.RequiredControl<RadioButton>("JsonRadio");
            Button ok = this.RequiredControl<Button>("OkButton");
            Button cancel = this.RequiredControl<Button>("CancelButton");

            EncodingFormat fmt = initial ?? EncodingFormat.Json;
            switch (fmt)
            {
                case EncodingFormat.Binary:
                    binary.IsChecked = true;
                    break;
                case EncodingFormat.Xml:
                    xml.IsChecked = true;
                    break;
                default:
                    json.IsChecked = true;
                    break;
            }

            ok.Click += (_, _) =>
            {
                if (binary.IsChecked == true)
                {
                    Result = EncodingFormat.Binary;
                }
                else if (xml.IsChecked == true)
                {
                    Result = EncodingFormat.Xml;
                }
                else
                {
                    Result = EncodingFormat.Json;
                }
                Close(Result);
            };
            cancel.Click += (_, _) => Close(null);
        }

        private void InitializeComponent()
        {
            AvaloniaXamlLoader.Load(this);
        }
    }
}
