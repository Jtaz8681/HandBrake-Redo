namespace HandBrake.App.Core.Library.Scanning
{
    using System;
    using System.Collections.Generic;
    using System.Text.RegularExpressions;

    using HandBrake.App.Core.Library.Model;

    public static class ExclusionFilter
    {
        /// <summary>Upper bound for one glob evaluation: a pathological user pattern must never stall a scan.</summary>
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// A file is excluded when any pattern matches its file name, its path relative to the root
        /// ('/' separated), or the name of any parent folder between root and file.
        /// </summary>
        public static bool IsExcluded(LibraryDefinition definition, string relativePath)
        {
            if (definition.ExcludePatterns == null || definition.ExcludePatterns.Count == 0)
            {
                return false;
            }

            string rel = relativePath.Replace('\\', '/').TrimStart('/');
            string fileName = rel.Substring(rel.LastIndexOf('/') + 1);

            foreach (string rawPattern in definition.ExcludePatterns)
            {
                string pattern = (rawPattern ?? string.Empty).Trim().Replace('\\', '/');
                if (pattern.Length == 0)
                {
                    continue;
                }

                if (IsMatch(pattern, fileName) || IsMatch(pattern, rel))
                {
                    return true;
                }

                int cut = rel.LastIndexOf('/');
                while (cut > 0)
                {
                    string parentName = rel.Substring(rel.LastIndexOf('/', cut - 1) + 1, cut - rel.LastIndexOf('/', cut - 1) - 1);
                    if (IsMatch(pattern, parentName))
                    {
                        return true;
                    }

                    cut = rel.LastIndexOf('/', cut - 1);
                }
            }

            return false;
        }

        private static bool IsMatch(string pattern, string value)
        {
            if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
            {
                return pattern.Equals(value, StringComparison.OrdinalIgnoreCase);
            }

            string regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            try
            {
                return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                // A pattern that cannot be evaluated in time is treated as not excluding anything (never as a hang).
                return false;
            }
        }
    }
}
