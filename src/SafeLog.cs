using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using MelonLoader;

namespace ITDCoop
{
    /// <summary>The mod's lines in MelonLoader's log. Players post that file in bug reports, so no addresses, names or Steam ids get into it.</summary>
    sealed class SafeLog
    {
        static readonly Regex V4 = new Regex(@"(?<![\d.])\d{1,3}(?:\.\d{1,3}){3}(?::\d{1,5})?(?![\d.]*\d)", RegexOptions.Compiled);
        static readonly Regex V6 = new Regex(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{1,4})*(?![\w:])|(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){1,6}:[0-9A-Fa-f:]*|::ffff:", RegexOptions.Compiled);
        static readonly Regex Steam = new Regex(@"(?<!\d)7656\d{13}(?!\d)", RegexOptions.Compiled);
        static readonly Dictionary<Regex, string> hidden = new Dictionary<Regex, string>();

        readonly MelonLogger.Instance to;
        internal SafeLog(MelonLogger.Instance to) { this.to = to; }

        /// A name or an address as the player typed it, and what the log says instead.
        internal static void Hide(string text, string instead)
        {
            lock (hidden) foreach (var x in new List<Regex>(hidden.Keys)) if (hidden[x] == instead) hidden.Remove(x);
            if (string.IsNullOrWhiteSpace(text) || text.Length < 3 || text is "Host" or "Player 2") return;
            var words = new Regex(@"(?<!\w)" + Regex.Escape(text) + @"(?!\w)", RegexOptions.IgnoreCase); // not a part of another word
            lock (hidden) hidden[words] = instead;
        }

        internal static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            lock (hidden) foreach (var kv in hidden) s = kv.Key.Replace(s, kv.Value);
            return Steam.Replace(V6.Replace(V4.Replace(s, "<address>"), "<address>"), "<steam id>");
        }

        internal void Msg(string s) => to.Msg(Clean(s));
        internal void Warning(string s) => to.Warning(Clean(s));
        internal void Error(string s) => to.Error(Clean(s));
    }
}
