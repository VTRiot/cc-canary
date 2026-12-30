namespace CcCanary.Core.State;

// docs/10 section 1: whole-product state (IDs S0-S7).
public enum OverallState
{
    S0NotInstalled,
    S1FirstSetup,
    S2Inspecting,
    S3Watching,
    S4PartiallyWatching,
    S5Alert,
    S6Paused,
    S7Disconnected,
}

// docs/10 section 2: per-place state (IDs P0-P7).
public enum PlaceState
{
    P0NotListed,
    P1Inspecting,
    P2Watching,
    P3PartialGap,
    P4CannotPlace,
    P5Allowing,
    P6RangCleaning,
    P7Unknown,
}

public readonly record struct Transition<TState>(bool Accepted, TState State) where TState : struct, Enum
{
    public static Transition<TState> Ok(TState s) => new(true, s);
    // On rejection, State echoes the unchanged current state.
    public static Transition<TState> Rejected(TState current) => new(false, current);
}
