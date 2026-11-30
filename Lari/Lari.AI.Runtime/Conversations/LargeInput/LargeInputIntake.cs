namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>The result of <see cref="LargeInputIntake.PrepareAsync"/>: either the text itself or the notice that stands for it.</summary>
public sealed record LargeInputOutcome(string ModelText, SavedLargeInput? Saved, LargeInputNotice? Notice);

/// <summary>
/// Decides whether a chat message goes to the model as typed, and builds what replaces it when it does not. The host calls this
/// before the run is created, so the run input, the history, a resumed run and a replay all hold the replacement.
/// </summary>
public sealed class LargeInputIntake(ChatInputOptions options, ILargeInputStore store)
{
    /// <summary>The validated options.</summary>
    public ChatInputOptions Options { get; } = options.EnsureValid();

    /// <summary>The store the saved messages are written to.</summary>
    public ILargeInputStore Store => store;

    /// <summary>True when <paramref name="text"/> is longer than the model context should take as is.</summary>
    public bool IsLarge(string? text) => text is not null && text.Length > Options.InlineInputCharacters;

    /// <summary>True when <paramref name="text"/> is longer than the absolute limit and must be refused.</summary>
    public bool IsOverLimit(string? text) => text is not null && text.Length > Options.MaxInputCharacters;

    /// <summary>
    /// Saves <paramref name="text"/> when it is large and returns the notice for it; a message within the inline limit is
    /// returned unchanged and nothing is written.
    /// </summary>
    public async Task<LargeInputOutcome> PrepareAsync(
        string text,
        string tenantId,
        string userId,
        string sessionId,
        LargeInputDelivery delivery = LargeInputDelivery.File,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsLarge(text)) return new LargeInputOutcome(text, null, null);
        if (IsOverLimit(text)) throw new ArgumentException("The text is longer than the absolute limit.", nameof(text));

        var saved = await store.SaveAsync(text, tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
        var notice = new LargeInputNotice(
            saved.FileId,
            saved.FileName,
            saved.ReadPath,
            saved.Characters,
            saved.Lines,
            saved.ApproxTokens,
            saved.LinesPerRead,
            LargeInputNotice.TakePreview(text, Options.PreviewCharacters),
            delivery);
        return new LargeInputOutcome(notice.Format(), saved, notice);
    }
}
