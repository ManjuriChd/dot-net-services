using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.Messaging;

/// <summary>
/// Server-to-client only. Clients listen for <c>message</c> (a <see cref="UserMessageDto"/> for that user)
/// and <c>readingsUpdated</c> (new sensor readings are available).
/// </summary>
[Authorize]
public sealed class AlarmHub : Hub
{
    public const string Path = "/hubs/alarms";
    public const string MessageEvent = "message";
    public const string ReadingsUpdatedEvent = "readingsUpdated";

    public override async Task OnConnectedAsync()
    {
        if (Roles.Canonical(Context.User?.GetRole()) == Roles.Admin)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, "Admins");
        }

        await base.OnConnectedAsync();
    }
}

public sealed class SubjectUserIdProvider : IUserIdProvider
{
    public string? GetUserId(HubConnectionContext connection) => connection.User?.FindFirst(XyzClaims.Subject)?.Value;
}

public interface IAlarmNotifier
{
    Task SendToUserAsync(Guid userId, UserMessageDto message, CancellationToken cancellationToken);

    Task BroadcastReadingsUpdatedAsync(CancellationToken cancellationToken);
}

public sealed class SignalRAlarmNotifier(IHubContext<AlarmHub> hub) : IAlarmNotifier
{
    public Task SendToUserAsync(Guid userId, UserMessageDto message, CancellationToken cancellationToken) =>
        hub.Clients.User(userId.ToString()).SendAsync(AlarmHub.MessageEvent, message, cancellationToken);

    public Task BroadcastReadingsUpdatedAsync(CancellationToken cancellationToken) =>
        hub.Clients.All.SendAsync(AlarmHub.ReadingsUpdatedEvent, DateTimeOffset.UtcNow, cancellationToken);
}
