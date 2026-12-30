using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    internal sealed class OutputQuery
    {
        internal const int DefaultMaxChars = 8192;
        internal const int Limit = 32768;
        public string Source { get; }
        public int MaxChars { get; }

        public OutputQuery(string source, int maxChars)
        {
            if (source != "build" && source != "test")
                throw new ArgumentException("source must be 'build' or 'test'.");
            if (maxChars < 1 || maxChars > Limit)
                throw new ArgumentException("maxChars must be an integer from 1 to " + Limit + ".");
            Source = source;
            MaxChars = maxChars;
        }

        public int StartOffset(int endOffset)
        {
            if (endOffset < 1) throw new InvalidOperationException("Invalid output document end position.");
            return Math.Max(1, endOffset - MaxChars - 1);
        }

        public static string Schema() => new JavaScriptSerializer().Serialize(new
        {
            type = "object",
            properties = new
            {
                source = new { type = "string", @enum = new[] { "build", "test" }, @default = "build" },
                maxChars = new { type = "integer", minimum = 1, maximum = Limit, @default = DefaultMaxChars,
                    description = "Maximum number of UTF-16 code units from the end of the selected pane." }
            },
            additionalProperties = false
        });

        public static OutputQuery Parse(IReadOnlyDictionary<string, string> args)
        {
            var source = "build";
            var maxChars = DefaultMaxChars;
            if (args == null) return new OutputQuery(source, maxChars);
            foreach (var pair in args)
            {
                if (pair.Key == "source") source = pair.Value;
                else if (pair.Key == "maxChars")
                {
                    if (pair.Value == null || pair.Value.IndexOf('\0') >= 0 ||
                        !int.TryParse(pair.Value, NumberStyles.None, CultureInfo.InvariantCulture, out maxChars))
                        throw new ArgumentException("maxChars must be an integer from 1 to " + Limit + ".");
                }
                else throw new ArgumentException("Unexpected output argument '" + pair.Key + "'.");
            }
            return new OutputQuery(source, maxChars);
        }
    }

    internal static class OutputReports
    {
        // The IDE supplies one extra character as a truncation probe. DTE can count
        // CRLF as one position, so enforce the wire limit on the actual UTF-16 text.
        public static string Tail(OutputQuery query, string sample)
        {
            if (sample == null)
                throw new InvalidOperationException("The " + query.Source + " output pane does not exist yet.");
            int start = sample.Length - query.MaxChars;
            if (start <= 0) return sample;
            if (char.IsLowSurrogate(sample[start]) || (sample[start] == '\n' && sample[start - 1] == '\r'))
                start++;
            return sample.Substring(start);
        }

        public static string Render(OutputQuery query, string sample, string warning = null)
        {
            string text = sample == null ? "" : Tail(query, sample);
            return new JavaScriptSerializer().Serialize(new
            {
                source = query.Source,
                status = warning != null ? "unavailable" : sample == null ? "missing" : sample.Length == 0 ? "empty" : "ok",
                warning,
                maxChars = query.MaxChars,
                text,
                truncated = sample != null && text.Length < sample.Length
            });
        }
    }
}
