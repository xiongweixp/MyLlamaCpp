using LlamaManager.Domain;

namespace LlamaManager.Core;

public interface IModelLibraryService
{
    Task<IReadOnlyList<ModelEntry>> ScanAsync(string directory, CancellationToken cancellationToken = default);
}
