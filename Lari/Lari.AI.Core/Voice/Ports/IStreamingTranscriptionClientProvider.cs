namespace Lari.AI.Core.Voice.Ports;

/// <summary>Resolves a tenant-scoped streaming transcription client.</summary>
public interface IStreamingTranscriptionClientProvider
{
    /// <summary>
    /// The client of the module for the tenant; <c>null</c> when the module cannot stream or is not configured, and the caller then
    /// transcribes whole utterances.
    /// </summary>
    /// <exception cref="Modules.Domain.ModuleNotEnabledException">The module is off for the tenant.</exception>
    ValueTask<IStreamingTranscriptionClient?> GetClientAsync(string module, string tenantId, CancellationToken cancellationToken = default);
}
