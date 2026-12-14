using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Chuanshu;

static class ConfigDocument
{
    public static byte[] Update(byte[] input, string group, string key, JsonNode? value)
    {
        var reader = new Utf8JsonReader(input, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("配置文件应为 JSON 对象");
        int root = (int)reader.TokenStartIndex;
        byte[] encoded = Encoding.UTF8.GetBytes(value?.ToJsonString() ?? "null");
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
            {
                var missing = new JsonObject { [key] = value?.DeepClone() };
                return Insert(input, root, root + 1, (int)reader.TokenStartIndex, group, missing, 4);
            }
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                continue;
            bool matches = reader.ValueTextEquals(group);
            reader.Read();
            if (!matches) { reader.Skip(); continue; }
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException($"配置项 {group} 应为对象");
            int section = (int)reader.TokenStartIndex;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return Insert(input, section, section + 1, (int)reader.TokenStartIndex, key, value, 8);
                bool keyMatches = reader.ValueTextEquals(key);
                reader.Read();
                int start = (int)reader.TokenStartIndex;
                reader.Skip();
                if (keyMatches)
                    return Replace(input, start, (int)reader.BytesConsumed, encoded);
            }
        }
        throw new JsonException("配置文件未结束");
    }

    static byte[] Insert(byte[] input, int start, int afterOpen, int close, string key, JsonNode? value, int indent)
    {
        // Inspect the object tokens rather than the surrounding comments to determine the comma placement.
        var reader = new Utf8JsonReader(input.AsSpan(start, close - start + 1), new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        reader.Read();
        reader.Read();
        bool empty = reader.TokenType == JsonTokenType.EndObject;
        string property = JsonValue.Create(key)!.ToJsonString() + ": " + (value?.ToJsonString() ?? "null");
        return Replace(input, afterOpen, afterOpen,
            Encoding.UTF8.GetBytes(Environment.NewLine + new string(' ', indent) + property + (empty ? "" : ",") + Environment.NewLine));
    }

    static byte[] Replace(byte[] input, int start, int end, byte[] value) =>
        [.. input.AsSpan(0, start), .. value, .. input.AsSpan(end)];
}
