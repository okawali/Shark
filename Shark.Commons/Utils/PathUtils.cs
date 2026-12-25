using Microsoft.Extensions.Configuration;
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Shark.Utils
{
    public static partial class PathUtils
    {
        [GeneratedRegex(@"\$\{(.+?)\}")]
        private static partial Regex PathReplacementRegex();

        /// <summary>
        /// Replaces all <c>${key}</c> placeholders in <paramref name="origin"/> using values from
        /// <paramref name="configuration"/> without interpreting <c>$</c> regex replacement tokens.
        /// Unknown keys are left unchanged.
        /// </summary>
        public static string ResolvePath(string origin, IConfiguration? configuration)
        {
            if (string.IsNullOrEmpty(origin) || configuration is null)
            {
                return origin;
            }

            return PathReplacementRegex().Replace(
                origin,
                match => configuration[match.Groups[1].Value] ?? match.Value);
        }

        /// <summary>
        /// Gets the application base directory without a trailing directory separator,
        /// while preserving filesystem roots (such as <c>/</c> or <c>C:\</c>).
        /// </summary>
        public static string GetApplicationRoot()
        {
            return Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        }
    }
}
