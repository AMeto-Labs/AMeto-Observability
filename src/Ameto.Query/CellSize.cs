using System.Runtime.InteropServices;
using System.Text.Json;

namespace Ameto.Query;

/// <summary>What a value of a table takes in memory, near enough to hold the table to a budget.</summary>
internal static class CellSize
{
    public static long Of(object? value)
    {
        switch (value)
        {
            case null:     return 0;
            case string s: return 24 + 2L * s.Length;
            case FoundInXml found:
            {
                // The names are the document's own strings, held by this place alone once it is gone.
                long bytes = 72 + 2L * found.Text.Length + 8L * found.Path.Length;
                foreach (string name in found.Path) bytes += 24 + 2L * name.Length;
                return bytes;
            }
            case FromRow row: return 40 + Of(row.Value);
            case JsonElement element:
            {
                // A copy of an element keeps 12 bytes for each of its tokens beside the text, which for
                // [1,1,…] is six times the text.
                var  raw    = JsonMarshal.GetRawUtf8Value(element);
                var  reader = new Utf8JsonReader(raw, new JsonReaderOptions { MaxDepth = int.MaxValue });
                long tokens = 0;
                while (reader.Read()) tokens++;
                return 96 + raw.Length + 12 * tokens;
            }
            case Dictionary<string, object?> map:
            {
                long bytes = 100;
                foreach (var (name, item) in map) bytes += 40 + 2L * name.Length + Of(item);
                return bytes;
            }
            case object?[] array:
            {
                long bytes = 24 + 8L * array.Length;
                foreach (object? item in array) bytes += Of(item);
                return bytes;
            }
            default: return 24;
        }
    }
}
