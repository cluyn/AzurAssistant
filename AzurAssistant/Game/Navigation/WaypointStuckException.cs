namespace AzurAssistant.Game.Navigation;

/// <summary>Raised when navigation to a waypoint or teleport node is blocked, stalled, or timed out after local recovery attempts.</summary>
public sealed class WaypointStuckException(string message, bool isTeleport = false) : NavigationException(message)
{
    public bool IsTeleport { get; } = isTeleport;
}
