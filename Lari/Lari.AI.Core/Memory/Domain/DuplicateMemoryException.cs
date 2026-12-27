namespace Lari.AI.Core.Memory.Domain;

/// <summary>A backend refused a new memory because the same user already has one with the same content (<see cref="MemoryContentKey"/>).</summary>
public sealed class DuplicateMemoryException(Exception? innerException = null)
    : InvalidOperationException("The user already has a memory with this content.", innerException);
