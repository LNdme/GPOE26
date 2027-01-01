using System.Text.RegularExpressions;

namespace GPOE26.ActivityEvents;

/// <summary>
/// Catalogue initial des événements métier versionnés (ADR-0002).
/// Toute évolution cassante crée une nouvelle version (.v2) sans rompre .v1.
/// </summary>
public static partial class ActivityEventTypes
{
    public const string UserRegisteredV1 = "user.registered.v1";
    public const string UserLoggedInV1 = "user.logged_in.v1";
    public const string UserLoginFailedV1 = "user.login_failed.v1";
    public const string UserIdentityLinkedV1 = "user.identity_linked.v1";
    public const string UserDeletedV1 = "user.deleted.v1";

    public const string WorkspaceCreatedV1 = "workspace.created.v1";
    public const string WorkspaceMemberAddedV1 = "workspace.member_added.v1";

    public const string ModelCredentialCreatedV1 = "model.credential.created.v1";
    public const string ModelCredentialRevokedV1 = "model.credential.revoked.v1";
    public const string ModelRequestCompletedV1 = "model.request.completed.v1";
    public const string ModelUsageRecordedV1 = "model.usage.recorded.v1";

    public const string AgentRunStartedV1 = "agent.run.started.v1";
    public const string AgentRunWaitingApprovalV1 = "agent.run.waiting_approval.v1";
    public const string AgentRunCompletedV1 = "agent.run.completed.v1";
    public const string AgentRunFailedV1 = "agent.run.failed.v1";
    public const string AgentRunCancelledV1 = "agent.run.cancelled.v1";

    public const string RepositoryConnectedV1 = "repository.connected.v1";

    [GeneratedRegex(@"^[a-z0-9]+(\.[a-z0-9_]+)+\.v(?<ver>[1-9][0-9]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionedEventTypeRegex();

    public static bool TryParseVersion(string? eventType, out int schemaVersion)
    {
        schemaVersion = 0;
        if (string.IsNullOrWhiteSpace(eventType))
            return false;

        var match = VersionedEventTypeRegex().Match(eventType);
        return match.Success && int.TryParse(match.Groups["ver"].ValueSpan, out schemaVersion);
    }

    public static int RequireValidVersion(string eventType)
    {
        if (!TryParseVersion(eventType, out var version))
        {
            throw new ArgumentException(
                $"Le type d'événement '{eventType}' doit respecter '<domaine>.<action>.v<N>' (ex. 'user.logged_in.v1').",
                nameof(eventType));
        }

        return version;
    }
}
