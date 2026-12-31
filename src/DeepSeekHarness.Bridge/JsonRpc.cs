using System;
using System.Collections.Generic;
using System.Text;

namespace DeepSeekHarness.Bridge
{
    /// <summary>
    /// Value-level JSON reading for the MCP endpoint.
    /// </summary>
    /// <remarks>
    /// Deliberately not a general parser. It extracts one member at a time by tracking
    /// string state and bracket depth, which is enough for JSON-RPC envelopes and keeps this
    /// assembly free of dependencies inside devenv.
    ///
    /// A hand-written reader is only safe if it never guesses: anything the helpers cannot
    /// read confidently comes back as null, and the caller answers with a protocol error.
    /// </remarks>
    internal static class JsonRpc
    {
        // Search arguments have their own "name". Read only direct members:
        // JSON-RPC permits params.arguments to precede params.name.
        internal static IEnumerable<KeyValuePair<string, string>> Members(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) yield break;
            int i = 0;
            void SkipSpace()
            {
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            }

            SkipSpace();
            if (i >= json.Length || json[i++] != '{') throw new FormatException("Expected a JSON object.");
            SkipSpace();
            while (i < json.Length && json[i] != '}')
            {
                var key = ReadQuoted(json, i, out var afterKey);
                if (key == null) throw new FormatException("Expected a JSON property name.");
                i = afterKey;
                SkipSpace();
                if (i >= json.Length || json[i++] != ':') throw new FormatException("Expected a colon after the property name.");
                SkipSpace();
                var end = ScanValue(json, i);
                if (end <= i) throw new FormatException("Expected a JSON property value.");
                yield return new KeyValuePair<string, string>(key, json.Substring(i, end - i));
                i = end;
                SkipSpace();
                if (i < json.Length && json[i] == '}') break;
                if (i >= json.Length || json[i++] != ',') throw new FormatException("Expected a comma between properties.");
                SkipSpace();
                if (i < json.Length && json[i] == '}') throw new FormatException("Trailing comma in JSON object.");
            }
            if (i >= json.Length) throw new FormatException("Incomplete JSON object.");
            i++;
            SkipSpace();
            if (i != json.Length) throw new FormatException("Unexpected text after JSON object.");
        }

        public static bool HasMember(string json, string name) => ReadRawMember(json, name) != null;

        public static string ReadRawMember(string json, string name)
        {
            foreach (var member in Members(json))
                if (member.Key == name) return member.Value;
            return null;
        }

        public static string ReadString(string json, string name)
        {
            var raw = ReadRawMember(json, name);
            return raw != null && raw[0] == '"' ? ReadQuoted(raw, 0, out _) : null;
        }

        // Preserve the original primitive type until the schema check. Once
        // decoded into the tool's string map, 1 and "1" are indistinguishable.
        public static IReadOnlyDictionary<string, string> ReadArguments(string argumentsJson, string schema = null)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (argumentsJson == null) return result;
            var properties = ReadRawMember(schema, "properties");
            foreach (var member in Members(argumentsJson))
            {
                var key = member.Key;
                var raw = member.Value;
                var field = ReadRawMember(properties, key);
                var type = ReadString(field, "type");
                var quoted = raw[0] == '"';
                if (type == "string" && !quoted)
                    throw new ArgumentException(key + " must be a string.");
                if (type == "array")
                {
                    if (quoted || raw[0] != '[') throw new ArgumentException(key + " must be an array.");
                    var item = ReadRawMember(field, "items");
                    var itemType = ReadString(item, "type");
                    int count = 0;
                    foreach (var value in ArrayValues(raw))
                    {
                        if (++count > 128) throw new ArgumentException(key + " has too many items.");
                        if (itemType == "string" && value[0] != '"')
                            throw new ArgumentException(key + " requires string entries.");
                        if (itemType == "object")
                        {
                            if (value[0] != '{') throw new ArgumentException(key + " requires object entries.");
                            // Keep array elements as JSON for the tool, after checking
                            // duplicate fields and types before any decoder can coerce them.
                            var members = ReadArguments(value, item);
                            var allowed = ReadRawMember(item, "properties");
                            foreach (var memberKey in members.Keys)
                                if (ReadRawMember(allowed, memberKey) == null)
                                    throw new ArgumentException(key + " contains an unknown field.");
                        }
                    }
                }
                if (type == "integer" && !long.TryParse(raw, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                    throw new ArgumentException(key + " must be an integer.");
                if (result.ContainsKey(key)) throw new ArgumentException("Duplicate argument " + key + ".");
                result.Add(key, quoted ? ReadQuoted(raw, 0, out _) : raw);
            }
            return result;
        }

        /// <summary>Returns the index just past the value starting at <paramref name="start"/>.</summary>
        internal static IEnumerable<string> ArrayValues(string json)
        {
            if (json.Length < 2 || json[0] != '[' || json[json.Length - 1] != ']')
                throw new FormatException("Expected an array.");
            int i = 1;
            while (i < json.Length - 1)
            {
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                var end = ScanValue(json, i);
                if (end <= i || end >= json.Length) throw new FormatException("Invalid array value.");
                yield return json.Substring(i, end - i);
                i = end;
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                if (i == json.Length - 1) yield break;
                if (json[i++] != ',') throw new FormatException("Invalid array separator.");
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                if (i >= json.Length - 1) throw new FormatException("Invalid array separator.");
            }
        }

        private static int ScanValue(string json, int start)
        {
            if (start < 0 || start >= json.Length) return -1;

            var c = json[start];

            if (c == '"')
            {
                var skipped = ReadQuoted(json, start, out var after);
                return skipped == null ? -1 : after;
            }

            if (c == '{' || c == '[')
            {
                var depth = 0;
                var inString = false;

                for (var i = start; i < json.Length; i++)
                {
                    var ch = json[i];

                    if (inString)
                    {
                        if (ch == '\\') i++;
                        else if (ch == '"') inString = false;
                        continue;
                    }

                    if (ch == '"') inString = true;
                    else if (ch == '{' || ch == '[') depth++;
                    else if (ch == '}' || ch == ']')
                    {
                        depth--;
                        if (depth == 0) return i + 1;
                    }
                }

                return -1;
            }

            // Literal: number, true, false, null.
            var end = start;
            while (end < json.Length && json[end] != ',' && json[end] != '}' && json[end] != ']' &&
                   !char.IsWhiteSpace(json[end]))
                end++;

            return end;
        }

        /// <summary>Reads a JSON string literal starting at the opening quote.</summary>
        internal static string ReadQuoted(string json, int start, out int afterEnd)
        {
            afterEnd = -1;
            if (start >= json.Length || json[start] != '"') return null;

            var sb = new StringBuilder();

            for (var i = start + 1; i < json.Length; i++)
            {
                var c = json[i];

                if (c == '\\')
                {
                    if (++i >= json.Length) return null;
                    var esc = json[i];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 >= json.Length) return null;
                            sb.Append((char)Convert.ToInt32(json.Substring(i + 1, 4), 16));
                            i += 4;
                            break;
                        default: return null;
                    }
                }
                else if (c == '"')
                {
                    afterEnd = i + 1;
                    return sb.ToString();
                }
                else
                {
                    if (c < ' ') return null;
                    sb.Append(c);
                }
            }

            return null;
        }

        /// <summary>Encodes a string as a JSON literal, including the surrounding quotes.</summary>
        public static string Quote(string value)
        {
            if (value == null) return "null";

            var sb = new StringBuilder(value.Length + 8);
            sb.Append('"');

            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }

            sb.Append('"');
            return sb.ToString();
        }
    }
}
