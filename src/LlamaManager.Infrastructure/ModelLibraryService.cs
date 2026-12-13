using System.Text.RegularExpressions;
using LlamaManager.Core;
using LlamaManager.Domain;

namespace LlamaManager.Infrastructure;

public sealed partial class ModelLibraryService : IModelLibraryService
{
    public Task<IReadOnlyList<ModelEntry>> ScanAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ModelEntry>>(() => Scan(directory, cancellationToken), cancellationToken);

    private static IReadOnlyList<ModelEntry> Scan(string directory, CancellationToken token)
    {
        var entries = new List<ModelEntry>();
        var directories = new[] { directory }.Concat(Directory.EnumerateDirectories(directory));
        foreach (var folder in directories)
        {
            token.ThrowIfCancellationRequested();
            var files = new DirectoryInfo(folder).EnumerateFiles("*.gguf").ToArray();
            var projector = files.Any(f => f.Name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase));
            var drafts = files.Where(f => f.Name.Contains("dspark", StringComparison.OrdinalIgnoreCase)).ToArray();
            var mainFiles = files.Where(f => !f.Name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) &&
                !f.Name.Contains("dspark", StringComparison.OrdinalIgnoreCase)).ToArray();
            var modelGroups = mainFiles.Select(f =>
            {
                var shard = ShardPattern().Match(f.Name);
                return shard.Success ? shard.Groups["prefix"].Value : Path.GetFileNameWithoutExtension(f.Name);
            }).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            bool ambiguousDraft = drafts.Length > 0 && (drafts.Length != 1 || modelGroups != 1);
            string? draftPath = drafts.Length == 1 && modelGroups == 1 ? drafts[0].FullName : null;
            var folderName = string.Equals(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                ? null : Path.GetFileName(folder);
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) || file.Name.Contains("dspark", StringComparison.OrdinalIgnoreCase)) continue;
                var match = ShardPattern().Match(file.Name);
                if (!match.Success)
                {
                    entries.Add(new ModelEntry(folderName ?? Path.GetFileNameWithoutExtension(file.Name), file.FullName, file.Length, true, projector, draftPath, ambiguousDraft) { IsEmbeddingModel = EmbeddingModelDetector.FromGguf(file.FullName) });
                    continue;
                }
                if (files.Any(f =>
                {
                    var other = ShardPattern().Match(f.Name);
                    return other.Success &&
                        string.Equals(other.Groups["prefix"].Value, match.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase) &&
                        other.Groups["count"].Value == match.Groups["count"].Value &&
                        string.CompareOrdinal(other.Groups["index"].Value, match.Groups["index"].Value) < 0;
                })) continue;
                int count = int.Parse(match.Groups["count"].Value);
                long size = 0;
                bool complete = count > 0;
                for (int i = 1; i <= count; i++)
                {
                    var shardName = $"{match.Groups["prefix"].Value}-{i:D5}-of-{count:D5}.gguf";
                    var shard = files.FirstOrDefault(f => string.Equals(f.Name, shardName, StringComparison.OrdinalIgnoreCase));
                    if (shard == null) complete = false;
                    else size += shard.Length;
                }
                entries.Add(new ModelEntry(folderName ?? match.Groups["prefix"].Value, file.FullName, size, complete, projector, draftPath, ambiguousDraft) { IsEmbeddingModel = EmbeddingModelDetector.FromGguf(file.FullName) });
            }
        }
        return entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    [GeneratedRegex(@"^(?<prefix>.+)-(?<index>\d{5})-of-(?<count>\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShardPattern();
}
