// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Extensions.Logging;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Human readable qualified with a locale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The LocalizedText is defined in <b>Part 3 - Address Space Model, Section 7.5</b>, titled
    /// <b>LocalizedText</b>.
    /// <br/></para>
    /// <para>
    /// This class provides a wrapper for posting text that is qualified with the locale
    /// that it is intended for.
    /// <br/></para>
    /// </remarks>
    /// <example>
    /// <para>The following example shows a very simple use of this class to localize a
    /// welcome message</para>
    /// <code lang="C#">
    /// LocalizedText welcomeUS = new LocalizedText( "Hi Everyone", "EN-US" );
    /// LocalizedText welcomeGB = new LocalizedText( "Hello Everyone", "EN-GB" );
    /// LocalizedText welcomeNoLocale = new LocalizedText( "Welcome" );
    ///
    /// Console.WriteLine( welcomeUS.ToString() );
    /// Console.WriteLine( welcomeGB.ToString() );
    /// Console.WriteLine( welcomeNoLocale.ToString() );
    /// </code>
    /// <code lang="Visual Basic">
    /// Dim welcomeUS As LocalizedText = New LocalizedText( "Hi Everyone", "EN-GB" )
    /// Dim welcomeGB As LocalizedText = New LocalizedText( "Hello Everyone", "EN-GB" )
    /// Dim welcomeNoLocale As LocalizedText = New LocalizedText( "Welcome" )
    ///
    /// Console.WriteLine( welcomeUS.ToString() )
    /// Console.WriteLine( welcomeGB.ToString() )
    /// Console.WriteLine( welcomeNoLocale.ToString() )
    /// </code>
    /// <para>
    /// This produces the following output:<br/>
    /// [EN-US]:Hi Everyone<br/>
    /// [EN-GB]:Hello Everyone<br/>
    /// Welcome<br/>
    /// </para>
    /// </example>
    public readonly struct LocalizedText :
        INullable,
        IEquatable<LocalizedText>,
        IFormattable
    {
        /// <summary>
        /// Returns an instance of a null LocalizedText.
        /// </summary>
        public static readonly LocalizedText Null;

        /// <summary>
        /// Returns true if the text is a null or empty string.
        /// Returns true even if the locale is a value != null or empty.
        /// </summary>
        public bool IsNullOrEmpty
            => m_translation == null && string.IsNullOrEmpty(m_text);

        /// <summary>
        /// Returns true if the localized text is null
        /// </summary>
        public bool IsNull
            => m_translation == null && m_text == null && m_locale == null;

        /// <summary>
        /// Default constructor
        /// </summary>
        public LocalizedText()
        {
            m_translation = null;
            m_locale = null;
            m_text = null;
        }

        /// <summary>
        /// Create a very simple localized text with default locale
        /// </summary>
        /// <param name="text">The plain text stored within this object</param>
        public LocalizedText(string? text)
        {
            m_translation = null;
            m_locale = null;
            m_text = Normalize(text);
        }

        /// <summary>
        /// Initializes the object with a locale and text.
        /// </summary>
        /// <param name="locale">The locale code applicable for the specified text</param>
        /// <param name="text">The text to store</param>
        [JsonConstructor]
        public LocalizedText(string? locale, string? text)
        {
            m_text = Normalize(text);
            m_locale = Normalize(locale);
            m_translation = LocalizedTextFormatAndTranslation.Create(locale, text);
        }

        /// <summary>
        /// Initializes the locale with a key, locale and text.
        /// </summary>
        /// <param name="key">A key used to look up the text for different locales</param>
        /// <param name="locale">The locale for the text provides</param>
        /// <param name="text">The localized text</param>
        public LocalizedText(string key, string locale, string text)
        {
            m_text = text;
            m_locale = Normalize(locale);
            m_translation = LocalizedTextFormatAndTranslation.Create(key, locale, text);
        }

        /// <summary>
        /// Formats the text with the arguments using the specified locale.
        /// </summary>
        public LocalizedText(string key, string locale, string text, params object[] args)
            : this(locale, text, LocalizedTextFormatAndTranslation.Create(key, locale, text, args))
        {
        }

        /// <summary>
        /// Creates text from a TranslationInfo object.
        /// </summary>
        public LocalizedText(TranslationInfo translationInfo)
            : this(LocalizedTextFormatAndTranslation.Create(translationInfo))
        {
        }

        /// <summary>
        /// Creates selected text while retaining the original translation fallback.
        /// </summary>
        /// <param name="locale">The locale used to display and format the selected text.</param>
        /// <param name="text">The selected text or format template.</param>
        /// <param name="translationInfo">The original fallback and formatting arguments, retained unchanged.</param>
        public LocalizedText(string locale, string text, TranslationInfo translationInfo)
            : this(locale, text, LocalizedTextFormatAndTranslation.Create(translationInfo))
        {
        }

        /// <summary>
        /// Creates a LocalizedText object from a dictionary of translations.
        /// The dictionary must contain at least one entry.
        /// Results in a localized text using the "mul" locale.
        /// </summary>
        /// <param name="translations">key = locale, value = text</param>
        /// <param name="translationInfo"></param>
        public LocalizedText(
            IReadOnlyDictionary<string, string> translations,
            TranslationInfo translationInfo = default)
            : this(LocalizedTextFormatAndTranslation.Create(translations, translationInfo))
        {
        }

        /// <summary>
        /// Creates a LocalizedText object from a dictionary of translations.
        /// The dictionary must contain at least one entry.
        /// Results in a localized text using the "mul" locale.
        /// </summary>
        /// <param name="key">A key used to look up the text for different locales</param>
        /// <param name="translations">key = locale, value = text</param>
        public LocalizedText(string key, IReadOnlyDictionary<string, string> translations)
            : this(LocalizedTextFormatAndTranslation.Create(key, translations))
        {
        }

        /// <summary>
        /// Create localized text
        /// </summary>
        /// <param name="translation"></param>
        /// <exception cref="ArgumentNullException"></exception>
        internal LocalizedText(LocalizedTextFormatAndTranslation? translation)
        {
            m_translation = translation;
            m_locale = Normalize(translation?.GetLocale());
            m_text = translation?.GetText(m_locale);
        }

        /// <summary>
        /// Initializes the object with a locale and text and translation object.
        /// </summary>
        /// <param name="locale">The locale code applicable for the specified text</param>
        /// <param name="text">The unformatted template, or encoded text for a multi-language value.</param>
        /// <param name="translation">The translation information</param>
        internal LocalizedText(string? locale, string? text, LocalizedTextFormatAndTranslation? translation)
        {
            // Retain an explicitly empty selected template so formatting does not substitute fallback text.
            m_text = translation == null ? Normalize(text) : text;
            m_locale = Normalize(locale);
            m_translation = translation;
        }

        /// <summary>
        /// The locale used to create the text. Empty locale identifiers are returned as null.
        /// </summary>
        public string? Locale
            => Normalize(m_locale ?? m_translation?.GetLocale());

        /// <summary>
        /// The localized text. Empty text is returned as null.
        /// </summary>
        public string? Text
            => Normalize(IsMultiLanguage ? m_text : m_translation?.FormatText(Locale, m_text) ?? m_text);

        /// <summary>
        /// Translations
        /// </summary>
        [JsonIgnore]
        public IReadOnlyDictionary<string, string>? Translations
            => Translation?.Translations;

        /// <summary>
        /// The information required to translate the text into other locales.
        /// </summary>
        [JsonIgnore]
        public TranslationInfo TranslationInfo
            => Translation?.TranslationInfo ?? default;

        /// <summary>
        /// Returns true if this LocalizedText uses the "mul" special locale.
        /// </summary>
        [JsonIgnore]
        public bool IsMultiLanguage
            => LocalizedTextFormatAndTranslation.IsMultiLanguage(m_locale);

        /// <summary>
        /// Convert this to multi-language format
        /// </summary>
        public LocalizedText AsMultiLanguage()
        {
            return
                Translation?.AsMultiLanguage(false, m_locale, m_text) ??
                LocalizedTextFormatAndTranslation.EncodeAsMulLocale(this);
        }

        /// <inheritdoc/>
        public override bool Equals(object? obj)
        {
            return obj switch
            {
                LocalizedText ltext => Equals(ltext),
                string str => Equals(str),
                _ => base.Equals(obj)
            };
        }

        /// <inheritdoc/>
        public bool Equals(LocalizedText ltext)
        {
            if (ltext.Locale != Locale &&
                !(string.IsNullOrEmpty(ltext.Locale) &&
                    string.IsNullOrEmpty(Locale)))
            {
                return false;
            }
            return ltext.Text == Text;
        }

        /// <inheritdoc/>
        public bool Equals(string? ltext)
        {
            if (!string.IsNullOrEmpty(Locale))
            {
                return false;
            }
            return ltext == Text;
        }

        /// <inheritdoc/>
        public static bool operator ==(LocalizedText value1, LocalizedText value2)
        {
            return value1.Equals(value2);
        }

        /// <inheritdoc/>
        public static bool operator !=(LocalizedText value1, LocalizedText value2)
        {
            return !value1.Equals(value2);
        }

        /// <summary>
        /// Returns a suitable hash code for the object.
        /// </summary>
        public override int GetHashCode()
        {
            if (Text == null && string.IsNullOrEmpty(Locale))
            {
                // Equals LocalizedText.Null, so hash like a null variant.
                return 0;
            }
            var hash = new HashCode();
            if (Text != null)
            {
                hash.Add(Text);
            }
            // Equals treats a null and an empty locale alike.
            if (!string.IsNullOrEmpty(Locale))
            {
                hash.Add(Locale);
            }
            return hash.ToHashCode();
        }

        /// <summary>
        /// Returns the string representation of the object.
        /// </summary>
        public override string ToString()
        {
            return ToString(null, null);
        }

        /// <summary>
        /// Returns the string representation of the object.
        /// </summary>
        /// <param name="format">(Unused). Always pass NULL/NOTHING</param>
        /// <param name="formatProvider">(Unused). Always pass NULL/NOTHING</param>
        /// <exception cref="FormatException">Thrown if non-null parameters are used</exception>
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            if (format == null)
            {
                return string.Format(formatProvider, "{0}", Text);
            }

            throw new FormatException(CoreUtils.Format("Invalid format string: '{0}'.", format));
        }

        /// <summary>
        /// Converts a string to a localized text.
        /// </summary>
        /// <param name="value">The string to store as localized text</param>
        public static LocalizedText From(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return Null;
            }
            return new LocalizedText(value);
        }

        /// <summary>
        /// Converts a string to a localized text.
        /// </summary>
        /// <param name="value">The string to store as localized text</param>
        public static explicit operator LocalizedText(string value)
        {
            return From(value);
        }

        /// <summary>
        /// Returns a LocalizedText filtered by the preferred locales according to OPC UA Part 4
        /// rules for 'mul' and 'qst'. (https://reference.opcfoundation.org/Core/Part4/v105/docs/5.4)
        /// </summary>
        /// <param name="preferredLocales">The list of preferred locales, possibly including 'mul'
        /// or 'qst' as the first entry.</param>
        /// <returns>A LocalizedText containing translations as specified by the rules.</returns>
        [Pure]
        public LocalizedText FilterByPreferredLocales(ArrayOf<string> preferredLocales)
        {
            LocalizedTextFormatAndTranslation? translation = Translation;
            return translation == null
                ? this
                : translation.FilterByPreferredLocales(this, preferredLocales);
        }

        /// <summary>
        /// Add translations to the localized text
        /// </summary>
        [Pure]
        public LocalizedText WithTranslations(IReadOnlyDictionary<string, string> translations)
        {
            if (translations == null || translations.Count == 0)
            {
                return this;
            }
            LocalizedTextFormatAndTranslation? translation = Translation;
            Dictionary<string, string> merged = translation?.Translations?
                .ToDictionary(k => k.Key, v => v.Value) ??
                [];
            foreach (KeyValuePair<string, string> kvp in translations)
            {
                merged[kvp.Key] = kvp.Value;
            }
            if (m_locale != null && m_text != null && !IsMultiLanguage)
            {
                merged[m_locale] = m_text;
            }
            return new LocalizedText(
                 m_locale,
                 m_text,
                 LocalizedTextFormatAndTranslation.Create(
                     merged,
                     translation?.TranslationInfo ?? default,
                     countTranslations: true));
        }

        /// <summary>
        /// Replace translation information
        /// </summary>
        [Pure]
        public LocalizedText WithTranslationInfo(TranslationInfo info)
        {
            if (info.IsNull)
            {
                return this;
            }
            LocalizedTextFormatAndTranslation? translation = Translation;
            if (translation?.TranslationInfo == info)
            {
                // immutable: the text keeps the instance it already has.
                return new LocalizedText(m_locale, m_text, translation);
            }
            return new LocalizedText(
                m_locale,
                m_text,
                translation?.WithTranslationInfo(info) ??
                LocalizedTextFormatAndTranslation.Create(null!, info));
        }

        /// <summary>
        /// Same as <see cref="LocalizedText(TranslationInfo)"/>, sharing the immutable translation of
        /// this text when it was created from the same <paramref name="info"/>.
        /// </summary>
        [Pure]
        internal LocalizedText SelectDefault(TranslationInfo info)
        {
            return IsCreatedFrom(info, out LocalizedTextFormatAndTranslation? translation)
                ? new LocalizedText(translation)
                : new LocalizedText(info);
        }

        /// <summary>
        /// Same as <see cref="LocalizedText(string, string, TranslationInfo)"/>, sharing the immutable
        /// translation of this text when it was created from the same <paramref name="info"/>.
        /// </summary>
        [Pure]
        internal LocalizedText SelectTranslation(string locale, string text, TranslationInfo info)
        {
            return IsCreatedFrom(info, out LocalizedTextFormatAndTranslation? translation)
                ? new LocalizedText(locale, text, translation)
                : new LocalizedText(locale, text, info);
        }

        /// <summary>
        /// Whether the translation of this text equals the one created from <paramref name="info"/> alone.
        /// </summary>
        private bool IsCreatedFrom(
            TranslationInfo info,
            [NotNullWhen(true)] out LocalizedTextFormatAndTranslation? translation)
        {
            translation = Translation;
            return translation != null &&
                translation.Translations == null &&
                translation.TranslationInfo == info &&
                !LocalizedTextFormatAndTranslation.IsMultiLanguage(info.Locale);
        }

        /// <summary>
        /// Copies translation dictionaries and formatting arguments without evaluating the text.
        /// </summary>
        /// <remarks>
        /// Formatting arguments may be null, strings, Boolean, Char, the integral and floating-point
        /// primitives, Decimal, DateTime, DateTimeOffset, TimeSpan or Guid. Other argument types are
        /// rejected without invoking their formatting or cloning methods. The caller must prevent
        /// concurrent mutation while copying. Existing constructors continue to borrow their inputs.
        /// Caller-supplied translation dictionaries must be concrete Dictionary instances with the default, ordinal or
        /// ordinal-ignore-case comparer. Other dictionary implementations or comparers are rejected
        /// because their lookup behavior cannot be preserved without retaining caller-owned state.
        /// SDK-decoded multi-language dictionaries are also supported. Encoded multi-language text
        /// retains its immutable representation.
        /// </remarks>
        /// <returns>A value retaining the selected locale, template and deferred translation fallback.</returns>
        /// <exception cref="ServiceResultException">A formatting argument or dictionary is unsupported.</exception>
        [Pure]
        public LocalizedText Copy()
        {
            if (m_translation?.IsEncoded == true)
            {
                return new LocalizedText(m_locale, m_text);
            }
            LocalizedTextFormatAndTranslation? translation = Translation;
            if (translation == null)
            {
                return this;
            }
            TranslationInfo info = translation.TranslationInfo;
            if (info.Args is object[] source)
            {
                object[] args = new object[source.Length];
                for (int i = 0; i < source.Length; i++)
                {
                    object? argument = source[i];
                    if (argument is not (null or string or bool or char or sbyte or byte or short or ushort or
                        int or uint or long or ulong or float or double or decimal or DateTime or
                        DateTimeOffset or TimeSpan or Guid))
                    {
                        throw new ServiceResultException(StatusCodes.BadNotSupported,
                            $"LocalizedText formatting argument at index {i} cannot be copied safely.");
                    }
                    args[i] = argument!;
                }
                info = info with { Args = args };
            }
            IReadOnlyDictionary<string, string>? translations = translation.Translations;
            if (translations != null)
            {
                IEqualityComparer<string> comparer = StringComparer.Ordinal;
                if (!translation.HasOwnedTranslations)
                {
                    if (translations is not Dictionary<string, string> dictionary ||
                        dictionary.GetType() != typeof(Dictionary<string, string>) ||
                        (!ReferenceEquals(dictionary.Comparer, EqualityComparer<string>.Default) &&
                            !ReferenceEquals(dictionary.Comparer, StringComparer.Ordinal) &&
                            !ReferenceEquals(dictionary.Comparer, StringComparer.OrdinalIgnoreCase)))
                    {
                        throw new ServiceResultException(StatusCodes.BadNotSupported,
                            "LocalizedText translation dictionary lookup behavior cannot be copied safely.");
                    }
                    comparer = dictionary.Comparer;
                }
                var copied = new Dictionary<string, string>(comparer);
                foreach (KeyValuePair<string, string> entry in translations)
                {
                    copied.Add(entry.Key, entry.Value);
                }
                translations = copied;
            }
            return new LocalizedText(m_locale, m_text,
                LocalizedTextFormatAndTranslation.Create(translations!, info, countTranslations: true));
        }

        /// <summary>
        /// Borrows raw text only when no locale or translation state needs to be retained.
        /// </summary>
        internal bool TryGetTextOnly(out string? text)
        {
            text = Normalize(m_text);
            return m_locale is null && m_translation is null;
        }

        /// <summary>
        /// Estimates the memory the text refers to: its strings, and what the decoded
        /// translations of a "mul" text take once they are used. A dictionary attached by the
        /// application is not counted, a copy of it is. The <see cref="FormatArguments"/> are
        /// not included.
        /// </summary>
        /// <param name="includeText">Whether to count the string of the text.</param>
        /// <param name="includeTranslation">Whether to count the translations.</param>
        internal long EstimateRetainedSize(bool includeText = true, bool includeTranslation = true)
        {
            long size = RetainedSizeEncoder.SizeOf(m_locale);
            LocalizedTextFormatAndTranslation? translation = includeTranslation ? m_translation : null;
            if (includeText && translation?.CountsText(m_locale, m_text) != true)
            {
                size += RetainedSizeEncoder.SizeOf(m_text);
            }
            return translation == null ? size : size + translation.EstimateRetainedSize(m_text);
        }

        /// <summary>
        /// The arguments to format the text with.
        /// </summary>
        internal object[]? FormatArguments => m_translation?.TranslationInfo.Args;

        /// <summary>
        /// The string of the text, which other texts may share.
        /// </summary>
        internal string? StoredText => m_text;

        /// <summary>
        /// The translations and arguments, which other texts may share.
        /// </summary>
        internal object? StoredTranslation => m_translation;

        /// <summary>
        /// Canonicalizes empty fields to the absent representation used by OPC UA encodings.
        /// </summary>
        private static string? Normalize(string? value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>
        /// The translation state, with a deferred "mul" JSON text decoded on
        /// first use.
        /// </summary>
        private LocalizedTextFormatAndTranslation? Translation
            => m_translation?.Resolve();

        /// <summary>
        /// Raw template; formatting must never consume an already formatted value.
        /// </summary>
        private readonly string? m_text;
        private readonly string? m_locale; // TODO: make union with m_translation?
        private readonly LocalizedTextFormatAndTranslation? m_translation;
    }

    /// <summary>
    /// Translation and formatting information for a LocalizedText.
    /// </summary>
    internal sealed class LocalizedTextFormatAndTranslation
    {
        /// <summary>
        /// Formats the text with the arguments using the specified locale.
        /// Creates a translation info object. Translations are empty
        /// </summary>
        public static LocalizedTextFormatAndTranslation Create(
            string key,
            string locale,
            string text,
            params object[] args)
        {
            return Create(new TranslationInfo(key, locale, text, args));
        }

        /// <summary>
        /// Creates text from a TranslationInfo object.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="translationInfo"/>
        /// is <c>null</c>.</exception>
        public static LocalizedTextFormatAndTranslation Create(
            TranslationInfo translationInfo)
        {
            if (translationInfo.IsNull)
            {
                throw new ArgumentNullException(nameof(translationInfo));
            }

            // If the translation info uses the "mul" locale, decode it into a
            // translations dictionary to use during formatting.
            string? locale = translationInfo.Locale;
            string? text = translationInfo.Text;
            return new LocalizedTextFormatAndTranslation(
                DecodeMulLocale(locale, text),
                translationInfo,
                ownedTranslations: true);
        }

        /// <summary>
        /// Initializes the object with a locale and text.
        /// </summary>
        /// <param name="locale">The locale code applicable for the specified text</param>
        /// <param name="text">The text to store</param>
        /// <remarks>
        /// Every decoder creates its values through this path, so a "mul"
        /// text is not parsed here: the JSON is decoded on first access of
        /// the translations (see <see cref="Resolve"/>). Decoding it eagerly
        /// made every decoded value with the "mul" locale pay for a JSON parse
        /// (and, for malformed text, a thrown exception) whether or not the
        /// translations were ever used.
        /// </remarks>
        public static LocalizedTextFormatAndTranslation? Create(
            string? locale,
            string? text)
        {
            if (!IsMultiLanguage(locale) || string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            return new LocalizedTextFormatAndTranslation(text!);
        }

        /// <summary>
        /// Initializes the locale with a key, locale and text.
        /// </summary>
        /// <param name="key">A key used to look up the text for different locales</param>
        /// <param name="locale">The locale for the text provides</param>
        /// <param name="text">The localized text</param>
        public static LocalizedTextFormatAndTranslation Create(
            string key,
            string locale,
            string text)
        {
            return new LocalizedTextFormatAndTranslation(
                DecodeMulLocale(locale, text),
                new TranslationInfo(key, locale, text),
                ownedTranslations: true);
        }

        /// <summary>
        /// Create a LocalizedText object from a dictionary of translations.
        /// </summary>
        /// <param name="key"></param>
        /// <param name="translations"></param>
        /// <returns></returns>
        public static LocalizedTextFormatAndTranslation? Create(
            string key,
            IReadOnlyDictionary<string, string> translations)
        {
            if ((translations == null || translations.Count == 0) && string.IsNullOrEmpty(key))
            {
                return null;
            }
            if (!string.IsNullOrEmpty(key))
            {
                return new LocalizedTextFormatAndTranslation(
                    translations, new TranslationInfo(key, null, null));
            }
            return new LocalizedTextFormatAndTranslation(translations);
        }

        /// <summary>
        /// Create a LocalizedText object from a dictionary of translations.
        /// </summary>
        /// <param name="translations"></param>
        /// <param name="translationInfo"></param>
        /// <param name="countTranslations">Whether the dictionary counts as memory of the text.</param>
        /// <returns></returns>
        public static LocalizedTextFormatAndTranslation? Create(
            IReadOnlyDictionary<string, string> translations,
            TranslationInfo translationInfo,
            bool countTranslations = false)
        {
            if ((translations == null || translations.Count == 0) && translationInfo.IsNull)
            {
                return null;
            }
            return new LocalizedTextFormatAndTranslation(
                translations,
                translationInfo,
                countTranslations: countTranslations);
        }

        /// <summary>
        /// Creates a translation object from a dictionary of translations.
        /// Either one of the arguments must not be null or empty.
        /// </summary>
        /// <param name="translations">key = locale, value = text</param>
        /// <param name="translationInfo">The optional translation info></param>
        /// <param name="ownedTranslations">Whether the dictionary has SDK-owned decoding or copying provenance.</param>
        /// <param name="countTranslations">Whether the dictionary counts as memory of the text,
        /// as an owned one does.</param>
        /// <exception cref="ArgumentException">Thrown if both arguments are null
        /// or empty.</exception>"
        private LocalizedTextFormatAndTranslation(
            IReadOnlyDictionary<string, string>? translations,
            TranslationInfo translationInfo = default,
            bool ownedTranslations = false,
            bool countTranslations = false)
        {
            if (translationInfo.IsNull &&
                (translations == null || translations.Count == 0))
            {
                throw new ArgumentException(
                    "At least one translation must be provided.",
                    nameof(translations));
            }
            KeyValuePair<string, string> first = translations?.FirstOrDefault() ?? default;
            TranslationInfo = translationInfo with
            {
                Text = translationInfo.Text ?? first.Value,
                Locale = translationInfo.Locale ?? first.Key
            };
            Translations = translations;
            HasOwnedTranslations = ownedTranslations;
            m_countTranslations = ownedTranslations || countTranslations;
        }

        /// <summary>
        /// Creates a placeholder for a "mul" text whose JSON is decoded on
        /// first use by <see cref="Resolve"/>.
        /// </summary>
        private LocalizedTextFormatAndTranslation(string encodedMulText)
        {
            m_encodedMulText = encodedMulText;
        }

        /// <summary>
        /// Returns the translation state to use: this object itself, or for a
        /// deferred "mul" text the decoded translations, or <c>null</c> when
        /// the text holds no usable translations. The result is cached; a race
        /// only decodes the same immutable text twice.
        /// </summary>
        public LocalizedTextFormatAndTranslation? Resolve()
        {
            if (m_encodedMulText == null)
            {
                return this;
            }
            LocalizedTextFormatAndTranslation? resolved = Volatile.Read(ref m_resolved);
            if (resolved == null)
            {
                ReadOnlyDictionary<string, string>? translations =
                    DecodeMulLocale(kMulLocale, m_encodedMulText);
                resolved = translations == null
                    ? s_unresolvable
                    : new LocalizedTextFormatAndTranslation(translations, ownedTranslations: true);
                Volatile.Write(ref m_resolved, resolved);
            }
            return ReferenceEquals(resolved, s_unresolvable) ? null : resolved;
        }

        /// <summary>
        /// Estimates the memory held in addition to <paramref name="text"/>.
        /// </summary>
        internal long EstimateRetainedSize(string? text)
        {
            long size = RetainedSizeEncoder.kObjectSize;
            if (m_encodedMulText != null)
            {
                return size + GetTranslationsSize(m_encodedMulText);
            }
            if (m_countTranslations && Translations != null)
            {
                size += GetTranslationsSize(Translations);
            }
            if (!ReferenceEquals(TranslationInfo.Text, text) &&
                !CountsText(TranslationInfo.Locale, TranslationInfo.Text))
            {
                size += RetainedSizeEncoder.SizeOf(TranslationInfo.Text);
            }
            return size + RetainedSizeEncoder.SizeOf(TranslationInfo.Key);
        }

        /// <summary>
        /// Whether the string of a text is the one of a translation that is counted.
        /// </summary>
        /// <param name="locale">The locale of the text.</param>
        /// <param name="text">The text.</param>
        internal bool CountsText(string? locale, string? text)
        {
            return m_countTranslations &&
                locale != null &&
                Translations != null &&
                Translations.TryGetValue(locale, out string? translation) &&
                ReferenceEquals(translation, text);
        }

        /// <summary>
        /// The size of the translations once they are decoded: copies of the strings, and one
        /// dictionary entry for each JSON array.
        /// </summary>
        private long GetTranslationsSize(string encodedMulText)
        {
            long size = Volatile.Read(ref m_translationsSize);
            if (size == 0)
            {
                size = RetainedSizeEncoder.SizeOf(encodedMulText);
                bool quoted = false;
                for (int i = 0; i < encodedMulText.Length; i++)
                {
                    switch (encodedMulText[i])
                    {
                        case '"':
                            quoted = !quoted;
                            break;
                        case '\\' when quoted:
                            i++;
                            break;
                        case '[' when !quoted:
                            size += kTranslationSize;
                            break;
                    }
                }
                Volatile.Write(ref m_translationsSize, size);
            }
            return size;
        }

        /// <summary>
        /// The size of the translations, which do not change. It is kept, because visiting an
        /// <see cref="IReadOnlyDictionary{TKey, TValue}"/> allocates.
        /// </summary>
        private long GetTranslationsSize(IReadOnlyDictionary<string, string> translations)
        {
            long size = Volatile.Read(ref m_translationsSize);
            if (size == 0)
            {
                size = RetainedSizeEncoder.kObjectSize;
                foreach (KeyValuePair<string, string> translation in translations)
                {
                    size += kTranslationSize +
                        ((translation.Key.Length + (long)(translation.Value?.Length ?? 0)) * sizeof(char));
                }
                Volatile.Write(ref m_translationsSize, size);
            }
            return size;
        }

        /// <summary>
        /// The memory of a decoded translation without its characters: two string headers and
        /// an entry of a dictionary that has just grown.
        /// </summary>
        private const int kTranslationSize = 128;

        /// <summary>
        /// The information required to format the text.
        /// </summary>
        public TranslationInfo TranslationInfo { get; }

        /// <summary>
        /// Translations
        /// </summary>
        public IReadOnlyDictionary<string, string>? Translations { get; }

        /// <summary>
        /// Indicates immutable encoded multi-language input rather than caller-supplied translation storage.
        /// </summary>
        internal bool IsEncoded => m_encodedMulText != null;

        /// <summary>
        /// Indicates translations decoded into SDK-owned immutable dictionary storage.
        /// </summary>
        internal bool HasOwnedTranslations { get; }

        /// <summary>
        /// Replaces formatting information while retaining provenance for the same translations dictionary.
        /// </summary>
        internal LocalizedTextFormatAndTranslation WithTranslationInfo(TranslationInfo info)
        {
            return new LocalizedTextFormatAndTranslation(
                Translations,
                info,
                ownedTranslations: HasOwnedTranslations,
                countTranslations: m_countTranslations);
        }

        /// <summary>
        /// Get locale
        /// </summary>
        public string? GetLocale()
        {
            return TranslationInfo.Locale;
        }

        /// <summary>
        /// Returns the unformatted template for the locale, or the original fallback.
        /// </summary>
        public string? GetText(string? locale)
        {
            return locale != null &&
                Translations != null &&
                Translations.TryGetValue(locale, out string? text)
                    ? text
                    : TranslationInfo.Text;
        }

        /// <summary>
        /// Formats the selected template with the retained arguments and selected locale.
        /// </summary>
        /// <returns></returns>
        public string? FormatText(string? locale = null, string? text = null)
        {
            locale ??= TranslationInfo.Locale;
            text ??= GetText(locale);

            if (string.IsNullOrWhiteSpace(text) ||
                TranslationInfo.Args == null ||
                TranslationInfo.Args.Length == 0)
            {
                return text;
            }

            CultureInfo culture = CultureInfo.InvariantCulture;
            if (!string.IsNullOrEmpty(locale))
            {
                try
                {
                    culture = new CultureInfo(locale);
                }
                catch
                {
                    culture = CultureInfo.InvariantCulture;
                }
            }
            try
            {
                return string.Format(culture, text, TranslationInfo.Args);
            }
            catch
            {
                return text;
            }
        }

        /// <summary>
        /// Returns a LocalizedText filtered by the preferred locales according
        /// to OPC UA Part 4 rules for 'mul' and 'qst'.
        /// (https://reference.opcfoundation.org/Core/Part4/v105/docs/5.4)
        /// </summary>
        /// <param name="localizedText">The text to filter</param>
        /// <param name="preferredLocales">The list of preferred locales, possibly
        /// including 'mul' or 'qst' as the first entry.</param>
        /// <returns>A LocalizedText containing translations as specified by the
        /// rules.</returns>
        [Pure]
        public LocalizedText FilterByPreferredLocales(
            LocalizedText localizedText,
            ArrayOf<string> preferredLocales)
        {
            if (preferredLocales.Count == 0)
            {
                return localizedText;
            }

            // Locale ids are matched case-insensitively (RFC 5646 language tags).

            // Handle if mul or qst are requested as per Part 4 rules
            // A null or empty locale id means "unknown" (Part 3 8.4) and is
            // skipped below.
            if (IsMultiLanguageRequest(preferredLocales[0]))
            {
                // If there are no further entries, return all languages available.
                // If there are more languages included after ‘mul’ or ‘qst’, return
                // only those languages from that list. A requested locale without
                // a translation is served by another region of the same language.
                if (preferredLocales.Count > 1 && Translations != null)
                {
                    var filtered = new Dictionary<string, string>();
                    for (int i = 1; i < preferredLocales.Count; i++)
                    {
                        string requested = preferredLocales[i];
                        if (!string.IsNullOrEmpty(requested) &&
                            (TryGetTranslation(requested, out string? key, out string? t) ||
                                TryGetLanguageTranslation(requested, out key, out t)))
                        {
                            filtered[key!] = t!;
                        }
                    }
                    if (filtered.Count > 0)
                    {
                        localizedText = new LocalizedText(Create(filtered, TranslationInfo, countTranslations: true));
                    }
                }
                return localizedText.AsMultiLanguage();
            }

            if (Translations == null || Translations.Count == 0)
            {
                // No translations - return what we have
                return localizedText;
            }

            // Try to find the first matching locale and then return a formatted text or the raw text
            foreach (string locale in preferredLocales)
            {
                if (!string.IsNullOrEmpty(locale) &&
                    TryGetTranslation(locale, out string? key, out string? text))
                {
                    return new LocalizedText(key, text, this);
                }
            }

            // Match language only e.g. en matches en-US and en-GB
            foreach (string locale in preferredLocales)
            {
                if (!string.IsNullOrEmpty(locale) &&
                    TryGetLanguageTranslation(locale, out string? key, out string? text))
                {
                    return new LocalizedText(key, text, this);
                }
            }

            // Return the first entry instead
            KeyValuePair<string, string> first = Translations.First();
            return new LocalizedText(first.Key, first.Value, this);
        }

        /// <summary>
        /// Finds the translation for the locale, compared case-insensitively
        /// (RFC 5646). Returns the locale as stored.
        /// </summary>
        private bool TryGetTranslation(string locale, out string? key, out string? text)
        {
            if (Translations != null)
            {
                if (Translations.TryGetValue(locale, out text))
                {
                    key = locale;
                    return true;
                }
                foreach (KeyValuePair<string, string> kvp in Translations)
                {
                    if (string.Equals(kvp.Key, locale, StringComparison.OrdinalIgnoreCase))
                    {
                        key = kvp.Key;
                        text = kvp.Value;
                        return true;
                    }
                }
            }
            key = null;
            text = null;
            return false;
        }

        /// <summary>
        /// Finds a translation in the language of the locale, ignoring the region,
        /// e.g. en matches en-US and en-GB.
        /// </summary>
        private bool TryGetLanguageTranslation(string locale, out string? key, out string? text)
        {
            if (Translations != null)
            {
                int index = locale.IndexOf('-', StringComparison.Ordinal);
                string language = index < 0 ? locale : locale.Substring(0, index);
                foreach (KeyValuePair<string, string> kvp in Translations)
                {
                    if ((kvp.Key.Length > language.Length &&
                        kvp.Key[language.Length] == '-' &&
                        kvp.Key.StartsWith(language, StringComparison.OrdinalIgnoreCase)) ||
                        string.Equals(kvp.Key, language, StringComparison.OrdinalIgnoreCase))
                    {
                        key = kvp.Key;
                        text = kvp.Value;
                        return true;
                    }
                }
            }
            key = null;
            text = null;
            return false;
        }

        /// <summary>
        /// Check for multi language locale
        /// </summary>
        /// <param name="locale"></param>
        /// <returns></returns>
        public static bool IsMultiLanguage(string? locale)
        {
            return string.Equals(locale, kMulLocale, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns true if the first requested locale asks for several languages ("mul" or "qst",
        /// Part 4 5.4).
        /// </summary>
        public static bool IsMultiLanguageRequest(string? locale)
        {
            return IsMultiLanguage(locale) ||
                string.Equals(locale, kQstLocale, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Encodes the translations to a JSON string according to the format specified
        /// in https://reference.opcfoundation.org/Core/Part3/v105/docs/8.5
        /// </summary>
        [Pure]
        public LocalizedText AsMultiLanguage(
            bool force = false,
            string? selectedLocale = null,
            string? selectedText = null)
        {
            var t = new List<string[]>();
            if (Translations == null || Translations.Count == 0)
            {
                // Get from translation info
                if (TranslationInfo.IsNull)
                {
                    return LocalizedText.Null;
                }
                string locale = selectedLocale ?? TranslationInfo.Locale ?? "en-US";
                string? text = selectedText ?? TranslationInfo.Text;
                if (!force)
                {
                    return new LocalizedText(locale, text, this);
                }
                t.Add([locale, FormatText(locale, text)!]);
            }
            else
            {
                foreach (KeyValuePair<string, string> kvp in Translations)
                {
                    t.Add([kvp.Key, FormatText(kvp.Key, kvp.Value)!]);
                }
            }
            if (t.Count == 1 && !force)
            {
                // No need to encode as mul locale if only one entry
                return new LocalizedText(t[0][0], GetText(t[0][0]), this);
            }
            return new LocalizedText(kMulLocale, Serialize(t), this);
        }

        /// <summary>
        /// Encodes the translations to a JSON string according to the format specified
        /// in https://reference.opcfoundation.org/Core/Part3/v105/docs/8.5
        /// </summary>
        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        public static LocalizedText EncodeAsMulLocale(LocalizedText localizedText)
        {
            if (localizedText.IsMultiLanguage)
            {
                return localizedText;
            }
            var t = new List<string[]>
            {
                new string[] { localizedText.Locale ?? "en-US", localizedText.Text ?? string.Empty }
            };
            return new LocalizedText(kMulLocale, Serialize(t));
        }

        /// <summary>
        /// If this is a "mul" locale, returns a dictionary of locale/text pairs from the
        /// JSON Text. Otherwise, returns null. The expected JSON structure is defined in
        /// https://reference.opcfoundation.org/Core/Part3/v105/docs/8.5
        /// </summary>
        private static ReadOnlyDictionary<string, string>? DecodeMulLocale(
            string? encodedLocale,
            string? encodedText)
        {
            if (!IsMultiLanguage(encodedLocale) || string.IsNullOrWhiteSpace(encodedText))
            {
                return null;
            }

            // the Part 3 8.5 form is a JSON object; anything else cannot parse,
            // so reject it without paying for a thrown and caught JsonException.
            if (encodedText!.TrimStart()[0] != '{')
            {
                return null;
            }
            var result = new Dictionary<string, string>();
            try
            {
                Dictionary<string, List<string[]>>? json = Deserialize(encodedText!);
                if (json != null && json.TryGetValue(kMulLocaleDictionaryKey, out List<string[]>? tValue))
                {
                    foreach (string[] pair in tValue)
                    {
                        if (pair.Length < 2)
                        {
                            continue;
                        }
                        string locale = pair[0];
                        string text = pair[1];
                        if (!string.IsNullOrEmpty(locale) && text != null)
                        {
                            result[locale] = text;
                        }
                    }
                }
            }
            catch
            {
                // TODO: Need to wire a logger here
                ILogger logger = AmbientMessageContext.Telemetry.CreateLogger<LocalizedText>();
                logger.FailedToParseMultiLocaleJson(encodedText);
                return null; // Return null if parsing fails
            }

            // valid json without any usable locale/text pair is not a
            // multi language text.
            if (result.Count == 0)
            {
                return null;
            }
            return new ReadOnlyDictionary<string, string>(result);
        }

        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        private static Dictionary<string, List<string[]>>? Deserialize(string encodedText)
        {
            return JsonSerializer.Deserialize<Dictionary<string, List<string[]>>>(encodedText);
        }

        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "JSON deserialization uses only primitive dictionary types.")]
        private static string Serialize(List<string[]> t)
        {
            return JsonSerializer.Serialize(
                new Dictionary<string, List<string[]>> { { kMulLocaleDictionaryKey, t } });
        }

        private const string kMulLocale = "mul";
        private const string kQstLocale = "qst";
        private const string kMulLocaleDictionaryKey = "t";
        private static readonly LocalizedTextFormatAndTranslation s_unresolvable = new(string.Empty);
        private readonly string? m_encodedMulText;
        private readonly bool m_countTranslations;
        private long m_translationsSize;
        private LocalizedTextFormatAndTranslation? m_resolved;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="LocalizedText"/>.
    /// </summary>
    internal static partial class LocalizedTextLog
    {
        [LoggerMessage(EventId = TypesEventIds.LocalizedText + 0, Level = LogLevel.Debug,
            Message = "Failed to parse mul locale JSON text: {Text}")]
        public static partial void FailedToParseMultiLocaleJson(this ILogger logger, string text);
    }
}
