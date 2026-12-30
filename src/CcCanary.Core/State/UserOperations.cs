namespace CcCanary.Core.State;

public enum UserOperation { StopWatching, ResumeWatching, AddPlace, RemovePlace, Uninstall }

public enum Availability
{
    Allowed,
    NotApplicable,                  // "—": the operation does not exist in this state
    Refused,                        // "できない"
    Waits,                          // "終わりを待つ"
    WaitsThenDecide,                // "判定の終わりを待ち、その後の状態で決める"
    AllowedReselectLimit,           // stop again: choose the time limit again
    AllowedPlacesOnly,              // add: places are written, but inspection and ringing wait for resume
    AllowedExceptAllowingPlaces,    // remove: not the places in P5/P6
    AllowedOnlyFailedPlaces,        // remove: only places that failed inspection (P4, P7)
    AllowedAfterHumanConfirmation,  // uninstall in an alert: through the cleanup confirmation window
    AllowedWithoutService,          // uninstall when the service is unreachable (docs/10 4-2)
    CancelsCleanupAndResumes,       // resume while a cleanup started during a pause: cancel it, then resume
}

// Design doc "利用者の操作": which operation can be done in which whole-product state.
public static class UserOperations
{
    public static Availability Check(ServiceCondition condition, UserOperation op,
        bool startupInspectionPending = false, bool cleaningStartedWhilePaused = false)
    {
        switch (condition)
        {
            case ServiceCondition.Watching:
                return op == UserOperation.ResumeWatching ? Availability.NotApplicable : Availability.Allowed;
            case ServiceCondition.Partial:
                if (op == UserOperation.ResumeWatching) return Availability.NotApplicable;
                // Do not stop while the startup inspection has places not yet inspected.
                if (op == UserOperation.StopWatching && startupInspectionPending) return Availability.Waits;
                return Availability.Allowed;
            case ServiceCondition.Paused:
                return op switch
                {
                    UserOperation.StopWatching => Availability.AllowedReselectLimit,
                    UserOperation.AddPlace => Availability.AllowedPlacesOnly,
                    _ => Availability.Allowed,
                };
            case ServiceCondition.Allowing:
                return op switch
                {
                    UserOperation.StopWatching => Availability.Refused,
                    UserOperation.ResumeWatching => Availability.NotApplicable,
                    UserOperation.RemovePlace => Availability.AllowedExceptAllowingPlaces,
                    _ => Availability.Allowed,
                };
            case ServiceCondition.Alert:
                return op switch
                {
                    UserOperation.StopWatching => Availability.Refused,
                    UserOperation.ResumeWatching => Availability.NotApplicable,
                    UserOperation.RemovePlace => Availability.AllowedOnlyFailedPlaces,
                    UserOperation.Uninstall => Availability.AllowedAfterHumanConfirmation,
                    _ => Availability.Allowed,
                };
            case ServiceCondition.Confirming:
                return op switch
                {
                    UserOperation.ResumeWatching => Availability.NotApplicable,
                    UserOperation.StopWatching or UserOperation.Uninstall => Availability.WaitsThenDecide,
                    _ => Availability.Waits,
                };
            case ServiceCondition.Disconnected:
                return op == UserOperation.Uninstall ? Availability.AllowedWithoutService : Availability.Refused;
            case ServiceCondition.Cleaning:
                if (op == UserOperation.ResumeWatching)
                    return cleaningStartedWhilePaused ? Availability.CancelsCleanupAndResumes : Availability.NotApplicable;
                return Availability.Waits;
            default:
                throw new ArgumentOutOfRangeException(nameof(condition));
        }
    }

    // Whether a given place can be removed ("場所を外す"). Combines the operation table with the place state
    // (docs/10 section 2: P5 and P6 cannot be removed; in an alert only places that failed inspection can).
    public static bool CanRemovePlace(ServiceCondition condition, PlaceState place)
    {
        var avail = Check(condition, UserOperation.RemovePlace);
        return avail switch
        {
            Availability.Allowed or Availability.AllowedExceptAllowingPlaces =>
                place is PlaceState.P1Inspecting or PlaceState.P2Watching or PlaceState.P3PartialGap
                    or PlaceState.P4CannotPlace or PlaceState.P7Unknown,
            Availability.AllowedOnlyFailedPlaces =>
                place is PlaceState.P4CannotPlace or PlaceState.P7Unknown,
            _ => false,
        };
    }
}
