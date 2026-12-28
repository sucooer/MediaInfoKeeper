using System;
using System.Text.RegularExpressions;

namespace MediaInfoKeeper.Common {
    internal static class PluginVersionUtility {
        // v1.7.6.7-beta.20 -> 1.7.6.7020 (same as its AssemblyVersion);
        // v1.7.6.7-beta -> 1.7.6.7000; v1.7.6.6 -> 1.7.6.6.
        private static readonly Regex VersionPattern = new(
            @"v?(\d+)\.(\d+)\.(\d+)\.(\d+)(?:-beta(?:\.(\d+))?)?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool TryParseComparableVersion(string label, out Version version) {
            version = null;
            if (string.IsNullOrWhiteSpace(label)) return false;
            var match = VersionPattern.Match(label);
            if (!match.Success) return false;
            if (!int.TryParse(match.Groups[1].Value, out var major) ||
                !int.TryParse(match.Groups[2].Value, out var minor) ||
                !int.TryParse(match.Groups[3].Value, out var build) ||
                !int.TryParse(match.Groups[4].Value, out var revision))
                return false;
            if (match.Value.IndexOf("-beta", StringComparison.OrdinalIgnoreCase) >= 0) {
                var betaNumber = 0;
                if (match.Groups[5].Success) int.TryParse(match.Groups[5].Value, out betaNumber);
                revision = revision * 1000 + betaNumber;
            }
            version = new Version(major, minor, build, revision);
            return true;
        }

        public static string ExtractVersionLabel(params string[] candidates) {
            foreach (var candidate in candidates) {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var match = VersionPattern.Match(candidate);
                if (match.Success)
                    return match.Value.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                        ? match.Value
                        : "v" + match.Value;
            }
            return null;
        }

        public static int CompareLabels(string left, string right) {
            var leftOk = TryParseComparableVersion(left, out var leftVersion);
            var rightOk = TryParseComparableVersion(right, out var rightVersion);
            if (leftOk && rightOk) return leftVersion.CompareTo(rightVersion);
            if (leftOk) return 1;
            if (rightOk) return -1;
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsStrictlyNewer(string candidate, string current) {
            return TryParseComparableVersion(candidate, out var candidateVersion) &&
                   TryParseComparableVersion(current, out var currentVersion) &&
                   candidateVersion > currentVersion;
        }
    }
}
