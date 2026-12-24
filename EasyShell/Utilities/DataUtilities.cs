using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasyShell.Utilities
{
    /// <summary>The utilities for data a script receives rather than writes: JSON from a web API, CSV from a spreadsheet, a zip from a download.</summary>
    internal static class DataUtilities
    {
        #region json
        /// <summary>
        /// json [-c] [--keys] [--length] [PATH] [file]: reads JSON (from the file, or the input) and prints the value at PATH - `.name`, `.items[0].id`, `.items[].name` for one line per element, `.["odd key"]`, or `.` for the whole document. Text prints as itself, without quotes, so `$id = (json .id reply.json)` is the id; numbers, booleans and null print as JSON, and objects and arrays as indented JSON (one line with -c). --keys lists an object's keys, --length counts an array, object or text. Exit 1 when the path leads nowhere, 2 when the input is not JSON.
        /// </summary>
        public static int Json(UtilityContext c)
        {
            const string usage = "json [-c] [--keys] [--length] [PATH] [file]";
            Options o = Options.Parse(c.Arguments, "cr", longNames: new Dictionary<string, string> { ["compact"] = "c", ["raw"] = "r", ["keys"] = "keys", ["length"] = "length" });
            if (o.Error is not null || o.Operands.Count > 2) return Options.Usage(c, o.Error ?? "expects a path and a file at most", usage);

            string path = ".";
            string source = "-";
            if (o.Operands.Count == 2) { path = o.Operands[0]; source = o.Operands[1]; }
            else if (o.Operands.Count == 1)
            {
                if (o.Operands[0].StartsWith('.') && !File.Exists(c.FullPath(o.Operands[0])) || o.Operands[0].StartsWith('[')) path = o.Operands[0];
                else source = o.Operands[0];
            }

            string? text = c.ReadFile(source);
            if (text is null) return 2;

            JsonNode? root;
            try { root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
            catch (JsonException e)
            {
                c.Error($"not valid JSON: {e.Message}");
                return 2;
            }

            List<JsonNode?> results;
            try { results = Select(root, path); }
            catch (FormatException e) { return Options.Usage(c, e.Message, usage); }
            if (results.Count == 0)
            {
                c.Error($"no value at '{path}'");
                return 1;
            }

            foreach (JsonNode? node in results)
            {
                if (o.Values.ContainsKey("keys"))
                {
                    if (node is JsonObject obj) foreach (string key in obj.Select(p => p.Key)) c.WriteLine(key);
                    else if (node is JsonArray array) for (int i = 0; i < array.Count; i++) c.WriteLine(i.ToString(CultureInfo.InvariantCulture));
                    else { c.Error($"'{path}' is not an object or an array"); return 1; }
                    continue;
                }
                if (o.Values.ContainsKey("length"))
                {
                    int? length = node switch
                    {
                        JsonObject obj => obj.Count,
                        JsonArray array => array.Count,
                        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>().Length,
                        _ => null,
                    };
                    if (length is null) { c.Error($"'{path}' has no length"); return 1; }
                    c.WriteLine(length.Value.ToString(CultureInfo.InvariantCulture));
                    continue;
                }
                c.WriteLine(Render(node, indented: !o.Has('c')));
            }
            return 0;
        }

        /// <summary>A value as the json utility prints it: text bare, everything else as JSON.</summary>
        internal static string Render(JsonNode? node, bool indented)
        {
            if (node is null) return "null";
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String) return value.GetValue<string>();

            using MemoryStream buffer = new();
            using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Indented = indented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                node.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.ToArray()).ReplaceLineEndings("\n");
        }

        /// <summary>Follows a path through a document; `[]` fans out over every element, so the result is a list.</summary>
        internal static List<JsonNode?> Select(JsonNode? root, string path)
        {
            List<JsonNode?> current = [root];
            int i = 0;
            if (path == ".") return current;
            while (i < path.Length)
            {
                List<JsonNode?> next = [];
                if (path[i] == '.')
                {
                    i++;
                    if (i < path.Length && path[i] == '[') continue;
                    int start = i;
                    while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                    string name = path[start..i];
                    if (name.Length == 0) throw new FormatException($"path '{path}' has an empty name");
                    foreach (JsonNode? node in current)
                    {
                        if (node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? child)) next.Add(child);
                        else if (node is JsonArray array && int.TryParse(name, out int index) && index >= 0 && index < array.Count) next.Add(array[index]);
                    }
                }
                else if (path[i] == '[')
                {
                    int close = path.IndexOf(']', i);
                    if (close < 0) throw new FormatException($"path '{path}' has an unclosed '['");
                    string inside = path[(i + 1)..close].Trim();
                    i = close + 1;
                    foreach (JsonNode? node in current)
                    {
                        if (inside.Length == 0)
                        {
                            if (node is JsonArray array) next.AddRange(array);
                            else if (node is JsonObject obj) next.AddRange(obj.Select(p => p.Value));
                        }
                        else if (inside.StartsWith('"') && inside.EndsWith('"') && inside.Length >= 2)
                        {
                            if (node is JsonObject obj && obj.TryGetPropertyValue(inside[1..^1], out JsonNode? child)) next.Add(child);
                        }
                        else if (int.TryParse(inside, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && node is JsonArray array)
                        {
                            if (index < 0) index += array.Count;
                            if (index >= 0 && index < array.Count) next.Add(array[index]);
                        }
                        else if (!int.TryParse(inside, out _) && node is JsonObject named && named.TryGetPropertyValue(inside, out JsonNode? byName)) next.Add(byName);
                    }
                }
                else throw new FormatException($"path '{path}' should start with '.', e.g. .items[0].name");
                current = next;
            }
            return current;
        }
        #endregion

        #region csv
        /// <summary>
        /// csv [-d SEP] [--header] [--json] FILE [COLUMN...]: the rows of a CSV file (or '-' for the input), quoted fields and all, with the first row taken as the header. Columns are named by header or numbered from 1; with none, every column. Output is CSV again - without the header unless --header asks for it, so it pipes straight into sort, uniq and wc - or with --json an array of objects, which the json utility reads.
        /// </summary>
        public static int Csv(UtilityContext c)
        {
            const string usage = "csv [-d SEP] [--header] [--json] FILE [COLUMN...]";
            Options o = Options.Parse(c.Arguments, "Hj", "d", new Dictionary<string, string> { ["header"] = "H", ["json"] = "j", ["delimiter="] = "d" });
            if (o.Error is not null || o.Operands.Count == 0) return Options.Usage(c, o.Error ?? "expects a file ('-' for the input)", usage);
            string separatorText = o.Value("d") ?? ",";
            if (separatorText == "\\t" || separatorText == "tab") separatorText = "\t";
            if (separatorText.Length != 1) return Options.Usage(c, "the separator is one character", usage);
            char separator = separatorText[0];

            string? text = c.ReadFile(o.Operands[0]);
            if (text is null) return 2;
            List<List<string>> rows = ParseCsv(text, separator);
            if (rows.Count == 0) return 0;

            List<string> header = rows[0];
            List<int> columns = [];
            foreach (string wanted in o.Operands.Skip(1))
            {
                int index = header.FindIndex(h => string.Equals(h.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && int.TryParse(wanted, out int number) && number >= 1 && number <= header.Count) index = number - 1;
                if (index < 0) return Options.Usage(c, $"no column '{wanted}'; the columns are {string.Join(", ", header)}", usage);
                columns.Add(index);
            }
            if (columns.Count == 0) columns = [.. Enumerable.Range(0, header.Count)];

            string Field(List<string> row, int index) => index < row.Count ? row[index] : "";

            if (o.Has('j'))
            {
                JsonArray array = [];
                foreach (List<string> row in rows.Skip(1))
                {
                    JsonObject obj = [];
                    foreach (int index in columns) obj[header[index]] = Field(row, index);
                    array.Add((JsonNode)obj);
                }
                c.WriteLine(Render(array, indented: true));
                return 0;
            }

            foreach (List<string> row in o.Has('H') ? rows : rows.Skip(1))
                c.WriteLine(string.Join(separator, columns.Select(index => Quote(Field(row, index), separator))));
            return 0;
        }

        /// <summary>RFC 4180: fields split at the separator, a quoted field may hold the separator, newlines and doubled quotes.</summary>
        internal static List<List<string>> ParseCsv(string text, char separator)
        {
            List<List<string>> rows = [];
            List<string> row = [];
            StringBuilder field = new();
            bool quoted = false, any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else quoted = false;
                    }
                    else field.Append(ch);
                    continue;
                }
                if (ch == '"' && field.Length == 0) { quoted = true; any = true; continue; }
                if (ch == separator) { row.Add(field.ToString()); field.Clear(); any = true; continue; }
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    if (any || field.Length > 0) { row.Add(field.ToString()); rows.Add(row); }
                    row = []; field.Clear(); any = false;
                    continue;
                }
                field.Append(ch);
                any = true;
            }
            if (any || field.Length > 0) { row.Add(field.ToString()); rows.Add(row); }
            return rows;
        }

        private static string Quote(string field, char separator)
            => field.IndexOfAny([separator, '"', '\n', '\r']) >= 0 ? '"' + field.Replace("\"", "\"\"") + '"' : field;
        #endregion

        #region unzip
        /// <summary>unzip [-l] [-d FOLDER] ARCHIVE: extracts every entry into the folder (the working directory by default), replacing files already there; -l lists the entries instead. `zip` is the other half.</summary>
        public static int Unzip(UtilityContext c)
        {
            const string usage = "unzip [-l] [-o] [-q] [-d FOLDER] ARCHIVE";
            Options o = Options.Parse(c.Arguments, "loq", "d");
            if (o.Error is not null || o.Operands.Count != 1) return Options.Usage(c, o.Error ?? "expects one archive", usage);
            string archive = c.FullPath(o.Operands[0]);
            if (!File.Exists(archive))
            {
                c.Error($"cannot find '{o.Operands[0]}'");
                return 9;
            }
            try
            {
                if (o.Has('l'))
                {
                    using ZipArchive zip = ZipFile.OpenRead(archive);
                    foreach (ZipArchiveEntry entry in zip.Entries)
                        c.WriteLine($"{entry.Length,10} {entry.LastWriteTime.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} {entry.FullName}");
                    return 0;
                }
                string target = c.FullPath(o.Value("d") ?? ".");
                Directory.CreateDirectory(target);
                ZipFile.ExtractToDirectory(archive, target, overwriteFiles: true);
                return 0;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                c.Error($"{o.Operands[0]}: {e.Message}");
                return 1;
            }
        }
        #endregion
    }
}
