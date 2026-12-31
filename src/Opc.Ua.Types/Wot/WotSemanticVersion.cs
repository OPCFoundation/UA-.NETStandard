// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// A strict SemVer revision identifier, which never carries build metadata in WoT.
    /// </summary>
    internal readonly struct WotSemanticVersion
    {
        private WotSemanticVersion(string major, string minor, string patch, string? prerelease)
        {
            Major = major;
            m_minor = minor;
            m_patch = patch;
            m_prerelease = prerelease;
        }

        /// <summary>
        /// Gets the canonical decimal major identifier.
        /// </summary>
        public string Major { get; }

        /// <summary>
        /// Gets whether the version has a prerelease suffix.
        /// </summary>
        public bool IsPrerelease => m_prerelease is not null;

        /// <summary>
        /// Gets whether this identifier has the reserved generated <c>0.0.0-N</c> form.
        /// </summary>
        public bool IsGenerated => Major == "0" &&
            m_minor == "0" &&
            m_patch == "0" &&
            m_prerelease is { Length: > 0 } &&
            m_prerelease[0] != '0' &&
            SemVerPrecedence.IsAsciiDecimal(m_prerelease.AsSpan());

        /// <summary>
        /// Parses an exact version identifier without normalization.
        /// </summary>
        public static bool TryParse(string? value, out WotSemanticVersion version)
        {
            version = default;
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }
            int dash = value.AsSpan().IndexOf('-');
            string[] core = (dash < 0 ? value : value[..dash]).Split('.');
            if (core.Length != 3 ||
                !IsCanonicalDecimal(core[0]) ||
                !IsCanonicalDecimal(core[1]) ||
                !IsCanonicalDecimal(core[2]))
            {
                return false;
            }
            string? prerelease = dash < 0 ? null : value[(dash + 1)..];
            if (prerelease is not null)
            {
                foreach (string part in prerelease.Split('.'))
                {
                    if (!IsValidPrereleaseIdentifier(part))
                    {
                        return false;
                    }
                }
            }
            version = new WotSemanticVersion(core[0], core[1], core[2], prerelease);
            return true;
        }

        /// <summary>
        /// Compares parsed versions by SemVer precedence.
        /// </summary>
        public int ComparePrecedence(WotSemanticVersion other)
        {
            int order = SemVerPrecedence.CompareDecimal(Major.AsSpan(), other.Major.AsSpan());
            if (order != 0)
            {
                return order;
            }
            order = SemVerPrecedence.CompareDecimal(m_minor.AsSpan(), other.m_minor.AsSpan());
            if (order != 0)
            {
                return order;
            }
            order = SemVerPrecedence.CompareDecimal(m_patch.AsSpan(), other.m_patch.AsSpan());
            if (order != 0)
            {
                return order;
            }
            return m_prerelease is null
                ? (other.m_prerelease is null ? 0 : 1)
                : (other.m_prerelease is null ? -1 :
                    SemVerPrecedence.ComparePrerelease(m_prerelease, other.m_prerelease));
        }

        private static bool IsCanonicalDecimal(string value)
        {
            return SemVerPrecedence.IsAsciiDecimal(value.AsSpan()) && (value.Length == 1 || value[0] != '0');
        }

        private static bool IsValidPrereleaseIdentifier(string value)
        {
            if (value.Length == 0)
            {
                return false;
            }
            foreach (char c in value)
            {
                if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-'))
                {
                    return false;
                }
            }
            return value.Length == 1 || value[0] != '0' || !SemVerPrecedence.IsAsciiDecimal(value.AsSpan());
        }

        private readonly string m_minor;
        private readonly string m_patch;
        private readonly string? m_prerelease;
    }
}
