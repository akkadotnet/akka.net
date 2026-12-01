//-----------------------------------------------------------------------
// <copyright file="PeerText.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Text;

namespace Akka.Remote
{
    /// <summary>
    /// INTERNAL API
    ///
    /// Makes text that a remote peer controls (a path, an actor name, an exception message built from
    /// one) safe to put in a log line. A peer could otherwise add line breaks and forge log entries.
    /// </summary>
    internal static class PeerText
    {
        /// <summary>Longest input logged; longer text is cut and ends in "...".</summary>
        public const int MaxLength = 256;

        /// <summary>
        /// Cuts <paramref name="text"/> to <see cref="MaxLength"/> characters, then writes each control
        /// character, and the Unicode line and paragraph separators, as a <c>\uXXXX</c> escape. Returns
        /// the input unchanged when it needs neither.
        /// </summary>
        public static string ForLog(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var truncated = text!.Length > MaxLength;
            var length = truncated ? MaxLength : text.Length;

            var firstEscape = -1;
            for (var i = 0; i < length; i++)
            {
                if (NeedsEscape(text[i]))
                {
                    firstEscape = i;
                    break;
                }
            }

            if (firstEscape < 0)
                return truncated ? text.Substring(0, MaxLength) + "..." : text;

            var sb = new StringBuilder(length + 16);
            sb.Append(text, 0, firstEscape);
            for (var i = firstEscape; i < length; i++)
            {
                var c = text[i];
                if (NeedsEscape(c))
                    sb.Append("\\u").Append(((int)c).ToString("X4"));
                else
                    sb.Append(c);
            }

            if (truncated)
                sb.Append("...");
            return sb.ToString();
        }

        private static bool NeedsEscape(char c) => char.IsControl(c) || c == '\u2028' || c == '\u2029';
    }
}
