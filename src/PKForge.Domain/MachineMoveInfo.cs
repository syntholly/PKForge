namespace PKForge.Domain;

/// <summary>A game's machine item and the move it teaches. Type, category and PP use the
/// game context; power, accuracy and effect use the shared current-reference move facts.</summary>
public sealed record MachineMoveInfo(string MachineName, string MoveName, MoveChoice Move);
