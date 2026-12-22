namespace PersonalAIAssistant.Memory.Api.DTOs;

/// <summary>
/// Stable public representation of a memory read result for API v1.
/// Persistence ownership and projection fields are intentionally omitted.
/// </summary>
public sealed record MemoryResponseDto(
    Guid MemoryId,
    string Summary,
    int TokenCount,
    string Importance,
    DateTime CreatedAt,
    bool Archived);
