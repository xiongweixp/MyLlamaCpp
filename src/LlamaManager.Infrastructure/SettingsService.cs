using System.Text.Json;
using LlamaManager.Core;
using LlamaManager.Domain;

namespace LlamaManager.Infrastructure;

public sealed class SettingsService : ISettingsService
{
    private readonly string path;
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public SettingsService(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaManager");
        path = Path.Combine(directory, "settings.json");
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            try
            {
                await using var stream = File.OpenRead(path);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                var settings = document.RootElement.Deserialize<AppSettings>(Options)
                    ?? throw new JsonException("Settings are empty.");
                if (!document.RootElement.TryGetProperty(nameof(AppSettings.IdleSleepSeconds), out _) &&
                    settings.IdleUnloadSeconds > 0 && settings.IdleUnloadSeconds < settings.IdleSleepSeconds)
                    settings.IdleSleepSeconds = settings.IdleUnloadSeconds;
                if (settings.SchemaVersion != 1)
                    throw new NotSupportedException($"Unsupported settings schema: {settings.SchemaVersion}");
                return settings;
            }
            catch (JsonException)
            {
                File.Move(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
                return new AppSettings();
            }
        }
        finally { gate.Release(); }
    }

    public async Task<string> EnsureFileAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
            {
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, true);
                await JsonSerializer.SerializeAsync(stream, new AppSettings(), Options, cancellationToken);
            }
            return path;
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(stream, settings, Options, cancellationToken);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            temporary = null;
        }
        finally
        {
            if (temporary != null && File.Exists(temporary)) File.Delete(temporary);
            gate.Release();
        }
    }
}
