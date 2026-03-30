// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Globalization;

namespace Microsoft.PowerToys.Settings.UI.Library.Helpers
{
    public static class OcrLanguageHelper
    {
        public static Language ResolvePreferredLanguage(string persistedValue, IEnumerable<Language> availableLanguages)
        {
            if (string.IsNullOrWhiteSpace(persistedValue))
            {
                return null;
            }

            List<Language> languages = availableLanguages.ToList();
            string normalizedValue = persistedValue.Trim();

            Language resolvedLanguage = languages.FirstOrDefault(language =>
                language.LanguageTag.Equals(normalizedValue, StringComparison.OrdinalIgnoreCase)
                || language.NativeName.Equals(normalizedValue, StringComparison.OrdinalIgnoreCase)
                || language.DisplayName.Equals(normalizedValue, StringComparison.OrdinalIgnoreCase));

            if (resolvedLanguage is not null)
            {
                return resolvedLanguage;
            }

            try
            {
                Language requestedLanguage = new(normalizedValue);
                return languages.FirstOrDefault(language =>
                    language.LanguageTag.Equals(requestedLanguage.LanguageTag, StringComparison.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(language =>
                        language.AbbreviatedName.Equals(requestedLanguage.AbbreviatedName, StringComparison.OrdinalIgnoreCase));
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
