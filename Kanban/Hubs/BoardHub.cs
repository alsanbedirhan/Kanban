using System.Collections.Concurrent;
using Kanban.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Kanban.Hubs
{
    [Authorize]
    public class BoardHub : Hub
    {
        // userId -> open connection ids, so a removed member can be dropped from the board group right away.
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> UserConnections = new();

        private readonly IKanbanRepository _kanbanRepository;

        public BoardHub(IKanbanRepository kanbanRepository)
        {
            _kanbanRepository = kanbanRepository;
        }

        public static string BoardGroup(long boardId) => $"board:{boardId}";

        public static IReadOnlyCollection<string> GetConnections(long userId) =>
            UserConnections.TryGetValue(userId.ToString(), out var connections)
                ? connections.Keys.ToList()
                : [];

        public override Task OnConnectedAsync()
        {
            if (Context.UserIdentifier is { } userId)
                UserConnections.GetOrAdd(userId, _ => new()).TryAdd(Context.ConnectionId, 0);
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            if (Context.UserIdentifier is { } userId && UserConnections.TryGetValue(userId, out var connections))
            {
                connections.TryRemove(Context.ConnectionId, out _);
                if (connections.IsEmpty)
                    UserConnections.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, byte>>(userId, connections));
            }
            return base.OnDisconnectedAsync(exception);
        }

        public async Task<bool> JoinBoard(long boardId)
        {
            if (!await _kanbanRepository.ValidateBoardWithBoardId(Context.User!.GetUserId(), boardId))
                return false;

            await Groups.AddToGroupAsync(Context.ConnectionId, BoardGroup(boardId));
            return true;
        }

        public Task LeaveBoard(long boardId) =>
            Groups.RemoveFromGroupAsync(Context.ConnectionId, BoardGroup(boardId));
    }
}
