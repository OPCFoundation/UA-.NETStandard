// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests that <see cref="ResourceManager"/> selects the same text whether it can share the
    /// translation of the stored text or has to create one, and that the stored text never changes.
    /// </summary>
    [TestFixture]
    [Category("ResourceManager")]
    [Parallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class ResourceManagerSharedTranslationTests
    {
        [TestCase("de-DE", "de-DE", "Hallo")]
        [TestCase("DE-de", "de-DE", "Hallo")]
        [TestCase("de-AT", "de-DE", "Hallo")]
        [TestCase("en-US", "en-US", "Hello")]
        [TestCase("EN-us", "en-US", "Hello")]
        [TestCase("ja-JP", "en-US", "Hello")]
        [TestCase("ja-JP;fr-CA", "fr-FR", "Bonjour")]
        public void KeyedTextIsSelectedByLocale(string locales, string expectedLocale, string expectedText)
        {
            using ResourceManager resourceManager = CreateResourceManager();
            var stored = new LocalizedText("greeting", "en-US", "Hello");
            TranslationInfo info = stored.TranslationInfo;

            // twice: a selection must not influence the next one.
            for (int ii = 0; ii < 2; ii++)
            {
                LocalizedText selected = resourceManager.Translate(locales.Split(';').ToArrayOf(), stored);

                Assert.That(selected.Locale, Is.EqualTo(expectedLocale));
                Assert.That(selected.Text, Is.EqualTo(expectedText));
                Assert.That(selected.TranslationInfo, Is.EqualTo(info));
                Assert.That(selected.Translations, Is.Null);
                Assert.That(stored.Locale, Is.EqualTo("en-US"));
                Assert.That(stored.Text, Is.EqualTo("Hello"));
            }
        }

        [TestCase("mul")]
        [TestCase("MUL")]
        [TestCase("qst")]
        [TestCase("Qst")]
        public void EveryTranslationIsReturnedForAMultiLanguageRequest(string locale)
        {
            using ResourceManager resourceManager = CreateResourceManager();
            var stored = new LocalizedText("greeting", "en-US", "Hello");

            LocalizedText selected = resourceManager.Translate([locale], stored);

            Assert.That(selected.IsMultiLanguage, Is.True);
            Assert.That(selected.Translations, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["en-US"] = "Hello",
                ["de-DE"] = "Hallo",
                ["fr-FR"] = "Bonjour"
            }));
        }

        [Test]
        public void TranslationsOfTheTextAreUsedWhenTheTablesHaveNone()
        {
            using ResourceManager resourceManager = CreateResourceManager();
            var stored = new LocalizedText(
                new Dictionary<string, string> { ["en-US"] = "Bye", ["it-IT"] = "Ciao" },
                new TranslationInfo("farewell", "en-US", "Bye"));

            LocalizedText italian = resourceManager.Translate(["it-IT"], stored);
            LocalizedText other = resourceManager.Translate(["ja-JP"], stored);

            Assert.That((italian.Locale, italian.Text), Is.EqualTo(("it-IT", "Ciao")));
            Assert.That((other.Locale, other.Text), Is.EqualTo(("en-US", "Bye")));
            Assert.That(italian.Translations, Has.Count.EqualTo(2));
        }

        [Test]
        public void ArgumentsAreFormattedForTheSelectedLocale()
        {
            using ResourceManager resourceManager = CreateResourceManager();
            resourceManager.Add("value", "de-DE", "Wert {0:N1}");
            var stored = new LocalizedText("value", "en-US", "Value {0:N1}", 1234.5);

            Assert.That(resourceManager.Translate(["de-DE"], stored).Text, Is.EqualTo("Wert 1.234,5"));
            Assert.That(resourceManager.Translate(["en-US"], stored).Text, Is.EqualTo("Value 1,234.5"));
            Assert.That(resourceManager.Translate(["ja-JP"], stored).Text, Is.EqualTo("Value 1,234.5"));
        }

        [Test]
        public void TranslationsAddedLaterAreSelected()
        {
            using ResourceManager resourceManager = CreateResourceManager();
            var stored = new LocalizedText("greeting", "en-US", "Hello");
            Assert.That(resourceManager.Translate(["es-ES"], stored).Text, Is.EqualTo("Hello"));

            resourceManager.Add("greeting", "es-ES", "Hola");

            LocalizedText selected = resourceManager.Translate(["es-ES"], stored);
            Assert.That((selected.Locale, selected.Text), Is.EqualTo(("es-ES", "Hola")));
        }

        [Test]
        public void WithTranslationInfoReplacesDifferentInfo()
        {
            var stored = new LocalizedText("greeting", "en-US", "Hello");
            var info = new TranslationInfo("other", "en-US", "Hello");

            Assert.That(stored.WithTranslationInfo(info).TranslationInfo, Is.EqualTo(info));
            Assert.That(stored.WithTranslationInfo(stored.TranslationInfo).TranslationInfo,
                Is.EqualTo(stored.TranslationInfo));
        }

#if NET6_0_OR_GREATER
        [Test]
        public void SelectingAStoredTextDoesNotAllocate()
        {
            using ResourceManager resourceManager = CreateResourceManager();
            var stored = new LocalizedText("greeting", "en-US", "Hello");
            ArrayOf<string> translated = ["de-DE"];
            ArrayOf<string> missing = ["ja-JP"];
            Select(1);

            long before = System.GC.GetAllocatedBytesForCurrentThread();
            Select(100);
            long allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(allocated, Is.Zero);

            void Select(int count)
            {
                for (int ii = 0; ii < count; ii++)
                {
                    resourceManager.Translate(translated, stored);
                    resourceManager.Translate(missing, stored);
                }
            }
        }
#endif

        private static ResourceManager CreateResourceManager()
        {
            var resourceManager = new ResourceManager(
                new ApplicationConfiguration(NUnitTelemetryContext.Create()));
            resourceManager.Add("greeting", "de-DE", "Hallo");
            resourceManager.Add("greeting", "fr-FR", "Bonjour");
            return resourceManager;
        }
    }
}
