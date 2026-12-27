namespace Lari.AI.Core.Privacy;

/// <summary>
/// A module's share of one data subject's data. <see cref="IDataSubjectEraser"/> calls every registered participant; a host that exports the
/// data of a subject calls <see cref="ExportAsync"/> on the same set, so what is erased is what is exported.
/// </summary>
public interface IDataSubjectParticipant
{
    /// <summary>Name of the data, as failures and exports report it.</summary>
    string Area { get; }

    /// <summary>The records kept about the subject.</summary>
    Task<IReadOnlyList<object>> ExportAsync(DataSubjectErasureRequest subject, CancellationToken cancellationToken = default);

    /// <summary>Removes them and returns how many were removed. Safe to repeat.</summary>
    Task<int> EraseAsync(DataSubjectErasureRequest subject, CancellationToken cancellationToken = default);
}
