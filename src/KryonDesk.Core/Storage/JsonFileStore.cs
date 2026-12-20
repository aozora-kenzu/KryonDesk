using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KryonDesk.Core.Storage;

// Utilitas baca/tulis JSON atomic agar file state tidak korup saat crash/restart
public static class JsonFileStore
{
    public static readonly JsonSerializerOptions DefaultOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T LoadOrDefault<T>(string filePath, Func<T> factory)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return factory();
            }

            var json = File.ReadAllText(filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return factory();
            }

            return JsonSerializer.Deserialize<T>(json, DefaultOptions) ?? factory();
        }
        catch
        {
            return factory();
        }
    }

    public static void SaveAtomic<T>(string filePath, T value)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(value, DefaultOptions);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* abaikan cleanup gagal */ }
            }
        }
    }
}
