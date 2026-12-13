using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaManager.Infrastructure;

public static class EmbeddingModelDetector
{
    public static bool ByName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        !name.Contains("rerank", StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(name, @"(?:embedding|feature[-_]extraction|(?:^|[-_])embed(?:$|[-_:.])|(?:^|[-_])bge[-_]|(?:^|[-_])e5[-_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool FromGguf(string path)
    {
        if (ByName(Path.GetFileNameWithoutExtension(path)) || ByName(Path.GetFileName(Path.GetDirectoryName(path)))) return true;
        try
        {
            using var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8);
            if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() is < 2 or > 3) return false;
            _ = reader.ReadUInt64();
            ulong count = reader.ReadUInt64();
            if (count > 100_000) return false;
            for (ulong i = 0; i < count; i++)
            {
                string key = ReadString(reader);
                uint type = reader.ReadUInt32();
                if ((key == "general.name" || key == "general.type" || key == "general.description") && type == 8)
                {
                    if (ByName(ReadString(reader))) return true;
                }
                else if (key == "general.tags" && type == 9)
                {
                    uint itemType = reader.ReadUInt32();
                    ulong items = reader.ReadUInt64();
                    if (items > 1024) throw new InvalidDataException();
                    for (ulong item = 0; item < items; item++)
                        if (itemType == 8) { if (ByName(ReadString(reader))) return true; }
                        else SkipValue(reader, itemType);
                }
                else if (key.EndsWith(".pooling_type", StringComparison.Ordinal) && type == 4)
                {
                    if (reader.ReadUInt32() is 1 or 2 or 3) return true;
                }
                else SkipValue(reader, type);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException or InvalidDataException) { }
        return false;
    }

    public static bool FromDirectory(string path, string? name = null)
    {
        if (ByName(name) || ByName(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))) return true;
        foreach (var candidate in new[] { Path.Combine(path, "config.json"), Path.Combine(path, "1_Pooling", "config.json"), Path.Combine(path, "modules.json") })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(candidate));
                if (string.Equals(Path.GetFileName(Path.GetDirectoryName(candidate)), "1_Pooling", StringComparison.OrdinalIgnoreCase) || JsonIndicatesEmbedding(document.RootElement)) return true;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    public static bool JsonIndicatesEmbedding(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return ByName(element.GetString());
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().Any(JsonIndicatesEmbedding);
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
            if ((property.Name is "label" or "labels" or "type" or "task" or "pipeline_tag" or "architectures" or "model_type") && JsonIndicatesEmbedding(property.Value)) return true;
        return false;
    }

    private static string ReadString(BinaryReader reader)
    {
        ulong length = reader.ReadUInt64();
        if (length > 4 * 1024 * 1024 || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position)) throw new InvalidDataException();
        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }

    private static void SkipValue(BinaryReader reader, uint type)
    {
        int bytes = type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };
        if (bytes > 0) { SkipBytes(reader, (ulong)bytes); return; }
        if (type == 8) { SkipBytes(reader, reader.ReadUInt64()); return; }
        if (type == 9)
        {
            uint itemType = reader.ReadUInt32();
            ulong count = reader.ReadUInt64();
            if (count > 1_000_000 || itemType == 9) throw new InvalidDataException();
            for (ulong i = 0; i < count; i++) SkipValue(reader, itemType);
            return;
        }
        throw new InvalidDataException();
    }

    private static void SkipBytes(BinaryReader reader, ulong count)
    {
        if (count > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position)) throw new InvalidDataException();
        reader.BaseStream.Seek((long)count, SeekOrigin.Current);
    }
}
