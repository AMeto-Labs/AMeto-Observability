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
