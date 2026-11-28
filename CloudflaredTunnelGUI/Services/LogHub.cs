using System;
using System.Collections.Generic;
using System.Text;

namespace CloudflaredTunnelGUI.Services
{
    public enum LogKind { Info, Error, Warn, Success, Debug }

    public class LogLine
    {
        public DateTime Time { get; set; }
        /// <summary>null = a system message (binary update, backup, setup commands ...).</summary>
        public string ProfileId { get; set; }
        public string Source { get; set; }
        public string Text { get; set; }
        public LogKind Kind { get; set; }
    }

    /// <summary>
    /// One shared console for the whole app (like the Android console): every tunnel and every
    /// system action writes here; the main window shows it, filters it and saves it.
    /// Keeps only the last MaxLines lines (no unbounded memory growth).
    /// </summary>
    public static class LogHub
    {
        public const int MaxLines = 1000;

        private static readonly object Sync = new object();
        private static readonly List<LogLine> Lines = new List<LogLine>();

        /// <summary>Raised on the thread that called Add (subscribers must marshal to the UI thread).</summary>
        public static event Action<LogLine> LineAdded;
        public static event Action Cleared;

        public static LogKind Classify(string msg)
        {
            string m = msg ?? "";
            if (m.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
                m.IndexOf(" ERR ", StringComparison.Ordinal) >= 0 ||
                m.IndexOf("\u2717", StringComparison.Ordinal) >= 0) return LogKind.Error;

            if (m.IndexOf("[WARN]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf(" WRN ", StringComparison.Ordinal) >= 0) return LogKind.Warn;

            if (m.IndexOf("[SUCCESS]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf("\u2713", StringComparison.Ordinal) >= 0) return LogKind.Success;

            if (m.IndexOf("[DEBUG]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf(" DBG ", StringComparison.Ordinal) >= 0) return LogKind.Debug;

            return LogKind.Info;
        }

        public static void Add(string profileId, string source, string text)
        {
            if (text == null) return;

            var line = new LogLine
            {
                Time = DateTime.Now,
                ProfileId = profileId,
                Source = source,
                Text = text,
                Kind = Classify(text)
            };

            lock (Sync)
            {
                Lines.Add(line);
                if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
            }

            var handler = LineAdded;
            if (handler != null) handler(line);
        }

        /// <summary>A message that does not belong to any tunnel.</summary>
        public static void Sys(string text)
        {
            Add(null, "SYSTEM", text);
        }

        public static List<LogLine> Snapshot()
        {
            lock (Sync) { return new List<LogLine>(Lines); }
        }

        public static void Clear()
        {
            lock (Sync) { Lines.Clear(); }
            var handler = Cleared;
            if (handler != null) handler();
        }

        public static string Format(IEnumerable<LogLine> lines)
        {
            var sb = new StringBuilder();
            foreach (var l in lines)
            {
                sb.Append('[').Append(l.Time.ToString("HH:mm:ss")).Append("] ");
                if (!string.IsNullOrEmpty(l.Source)) sb.Append('[').Append(l.Source).Append("] ");
                sb.AppendLine(l.Text);
            }
            return sb.ToString();
        }
    }
}
