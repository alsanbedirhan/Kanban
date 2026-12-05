using Kanban.Entities;
using Kanban.Models;
using Kanban.Security;
using Kanban.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Kanban.Repositories
{
    public class KanbanRepository : IKanbanRepository
    {
        private readonly KanbanDbContext _context;
        private readonly TimeProvider _time;
        private readonly IBoardNotifier _notifier;
        private readonly IMemoryCache _cache;
        public KanbanRepository(KanbanDbContext context, IMemoryCache cache, TimeProvider time, IBoardNotifier notifier)
        {
            _context = context;
            _cache = cache;
            _time = time;
            _notifier = notifier;
        }

        private const int NotificationMessageMaxLength = 500;


        private async Task SendNotification(long userId, string message)
        {
            if (userId <= 0 || string.IsNullOrWhiteSpace(message))
                return;

            message = message.Trim();
            if (message.Length > NotificationMessageMaxLength)
                message = message[..(NotificationMessageMaxLength - 3)] + "...";

            var now = _time.LocalNow();
            var notification = new UserNotification
            {
                UserId = userId,
                Message = message,
                CreatedAt = now,
                IsDeleted = false
            };

            await _context.UserNotifications.AddAsync(notification);
            await _context.SaveChangesAsync();

            await _notifier.UserUpdatesChanged(userId);
        }

        public Task NotifyUser(long userId, string message) => SendNotification(userId, message);

        private static string BuildCommentNotificationPreview(string message)
        {
            var preview = InputSanitizer.SanitizePlainText(message);
            if (preview.Length > 120)
                preview = preview[..117] + "...";
            return preview;
        }

        public async Task<Board> AddBoard(long userId, string title)
        {
            var now = _time.LocalNow();
            var b = new Board
            {
                Title = title,
                IsActive = true,
                UserId = userId,
                UpdatedAt = now,
                CreatedAt = now,
                BoardColumns = [
                    new BoardColumn { IsActive = true, Title = "To Do" },
                    new BoardColumn { IsActive = true, Title = "Progress" },
                    new BoardColumn { IsActive = true, Title = "Done", IsResultColumn = true }
                ]
            };
            await _context.BoardMembers.AddAsync(new BoardMember
            {
                UserId = userId,
                Board = b,
                IsActive = true,
                RoleCode = "OWNER"
            });
            await _context.SaveChangesAsync();
            return b;
        }

        public async Task WorkInvite(long inviteId, long userId, long boardId, bool isAccepted)
        {
            await _context.UserInvites.Where(bc => bc.Id == inviteId)
                .ExecuteUpdateAsync(bc => bc
                .SetProperty(b => b.IsAccepted, isAccepted)
                .SetProperty(b => b.IsUsed, true));

            if (isAccepted)
            {
                await AddOrReactivateMember(userId, boardId, "MEMBER");

                var invite = await _context.UserInvites.AsNoTracking()
                    .Where(x => x.Id == inviteId)
                    .Select(x => new { x.SenderUserId, x.Board.Title })
                    .FirstOrDefaultAsync();

                if (invite != null)
                {
                    await SendNotification(invite.SenderUserId, $"Your invitation to board '{invite.Title}' was accepted.");
                    await SendNotification(userId, $"You successfully joined the board '{invite.Title}'.");
                }

                await TouchBoard(boardId);
            }

            await _notifier.UserUpdatesChanged(userId);
        }

        public async Task<BoardCard> AddCard(long userId, long boardId, long columnId, string title, string desc, DateOnly? dueDate, int warningDays, string highlightColor, long assigneeId, DateOnly? startDate, string calendarColor, bool isPrivate)
        {
            var b = new BoardCard
            {
                Title = title,
                Desc = desc,
                BoardColumnId = columnId,
                IsActive = true,
                CreatedBy = userId,
                DueDate = dueDate,
                WarningDays = warningDays,
                HighlightColor = highlightColor,
                AssigneeUserId = assigneeId > 0 ? assigneeId : null,
                CalendarColor = calendarColor,
                StartDate = startDate,
                IsPrivate = isPrivate
            };

            // Reading the last order and inserting must not interleave with another add/move.
            await InSerializableTransaction(async () =>
            {
                await _context.BoardCards
                    .Where(c => c.BoardColumnId == columnId && c.IsActive)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.OrderNo, x => x.OrderNo + 1));

                b.OrderNo = 1;
                await _context.BoardCards.AddAsync(b);
                await _context.SaveChangesAsync();
            });

            if (assigneeId > 0 && assigneeId != userId)
            {
                await SendNotification(assigneeId, $"You have been assigned to card '{title}'");
            }

            await TouchBoard(boardId);
            return b;
        }

        public async Task<BoardColumn> AddColumn(long boardId, string title, bool isResultColumn)
        {
            var b = new BoardColumn
            {
                BoardId = boardId,
                Title = title,
                IsActive = true,
                IsResultColumn = isResultColumn
            };
            await _context.BoardColumns.AddAsync(b);
            await _context.SaveChangesAsync();
            await TouchBoard(boardId);
            return b;
        }

        public async Task UpdateColumn(long boardId, long columnId, string title, bool isResultColumn)
        {
            await _context.BoardColumns
                .Where(c => c.Id == columnId && c.BoardId == boardId && c.IsActive)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Title, title)
                    .SetProperty(x => x.IsResultColumn, isResultColumn));

            await TouchBoard(boardId);
        }

        public async Task<bool> CheckBoardMembers(long userId, long boardId)
        {
            return await _context.BoardMembers.AnyAsync(x => x.BoardId == boardId && x.UserId == userId && x.IsActive);
        }

        public async Task<int> GetBoardMembersCount(long boardId)
        {
            return await _context.BoardMembers.CountAsync(x => x.BoardId == boardId && x.IsActive);
        }

        public async Task<int> GetInviteCountToday(long boardId)
        {
            var today = _time.LocalNow().Date;
            return await _context.UserInvites.CountAsync(x => x.BoardId == boardId && x.CreatedAt >= today);
        }

        public async Task AddUserToBoard(long userId, long boardId, string roleCode)
        {
            await AddOrReactivateMember(userId, boardId, roleCode);
            await TouchBoard(boardId);
        }

        // BoardMembers is keyed by (BoardId, UserId) and removal only sets IsActive = false,
        // so a former member already has a row: reactivate it instead of inserting a duplicate key.
        private async Task AddOrReactivateMember(long userId, long boardId, string roleCode)
        {
            var member = await _context.BoardMembers
                .FirstOrDefaultAsync(bm => bm.BoardId == boardId && bm.UserId == userId);

            if (member == null)
            {
                await _context.BoardMembers.AddAsync(new BoardMember
                {
                    BoardId = boardId,
                    IsActive = true,
                    RoleCode = roleCode,
                    UserId = userId
                });
            }
            else if (!member.IsActive)
            {
                member.IsActive = true;
                member.RoleCode = roleCode;
            }
            else
            {
                return;
            }

            await _context.SaveChangesAsync();
        }

        public async Task DeleteBoard(long userId, long boardId)
        {
            if (await _context.BoardMembers.AnyAsync(x => x.BoardId == boardId && x.UserId == userId && x.RoleCode == "OWNER"))
            {
                await _context.Boards.Where(bc => bc.Id == boardId && bc.IsActive)
                    .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.IsActive, false));
            }
            else
            {
                await _context.BoardMembers.Where(bc => bc.BoardId == boardId && bc.UserId == userId && bc.IsActive)
                   .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.IsActive, false));
                await _notifier.MemberRemoved(boardId, userId);
            }

            await TouchBoard(boardId);
        }

        public async Task DeleteCard(long cardId)
        {
            await _context.BoardCards.Where(bc => bc.Id == cardId && bc.IsActive)
                .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.IsActive, false));

            var board = await _context.BoardCards
                .Where(c => c.Id == cardId)
                .Select(c => new { c.BoardColumn.BoardId })
                .FirstOrDefaultAsync();

            if (board != null) await TouchBoard(board.BoardId);
        }

        public async Task DeleteColumn(long columnId)
        {
            await _context.BoardColumns.Where(bc => bc.Id == columnId && bc.IsActive)
                 .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.IsActive, false));

            var board = await _context.BoardColumns
             .Where(c => c.Id == columnId)
             .Select(c => new { c.BoardId })
             .FirstOrDefaultAsync();

            if (board != null) await TouchBoard(board.BoardId);
        }

        public async Task<Board?> GetBoard(long boardId)
        {
            return await _context.Boards.AsNoTracking()
                .Where(b => b.Id == boardId && b.IsActive)
                .FirstOrDefaultAsync();
        }

        public async Task<List<BoardColumnResultModel>> GetBoardDetail(long boardId, int pageSize)
        {
            return await _context.BoardColumns.AsNoTracking()
                .Where(bc => bc.BoardId == boardId && bc.IsActive)
                .Select(x => new BoardColumnResultModel
                {
                    Id = x.Id,
                    Title = x.Title,
                    IsResultColumn = x.IsResultColumn,
                    TotalCards = x.BoardCards.Count(y => y.IsActive),
                    Cards = x.BoardCards.Where(y => y.IsActive)
                        .OrderBy(y => y.OrderNo)
                        .Take(pageSize)
                        .Select(c => new BoardCardResultModel
                        {
                            Id = c.Id,
                            Title = c.Title ?? "",
                            Desc = c.Desc,
                            Order = c.OrderNo,
                            DueDate = c.DueDate,
                            StartDate = c.StartDate,
                            WarningDays = c.WarningDays,
                            HighlightColor = c.HighlightColor ?? "",
                            CalendarColor = c.CalendarColor ?? "",
                            AssigneeAvatar = c.AssigneeUser != null ? c.AssigneeUser.Avatar : "",
                            AssigneeName = c.AssigneeUser != null ? c.AssigneeUser.FullName : "",
                            AssigneeId = c.AssigneeUser != null ? c.AssigneeUser.Id : 0,
                            CreatedBy = c.CreatedBy,
                            IsPrivate = c.IsPrivate
                        }).ToList()
                }).ToListAsync();
        }
        public async Task<List<BoardCardResultModel>> GetMoreCardsForColumn(long columnId, int skipCount, int pageSize)
        {
            return await _context.BoardCards.AsNoTracking()
                .Where(c => c.BoardColumnId == columnId && c.IsActive)
                .OrderBy(c => c.OrderNo)
                .Skip(skipCount)
                .Take(pageSize)
                .Select(c => new BoardCardResultModel
                {
                    Id = c.Id,
                    Title = c.Title ?? "",
                    Desc = c.Desc,
                    Order = c.OrderNo,
                    DueDate = c.DueDate,
                    StartDate = c.StartDate,
                    WarningDays = c.WarningDays,
                    HighlightColor = c.HighlightColor ?? "",
                    CalendarColor = c.CalendarColor ?? "",
                    AssigneeAvatar = c.AssigneeUser != null ? c.AssigneeUser.Avatar : "",
                    AssigneeName = c.AssigneeUser != null ? c.AssigneeUser.FullName : "",
                    AssigneeId = c.AssigneeUser != null ? c.AssigneeUser.Id : 0,
                    CreatedBy = c.CreatedBy,
                    IsPrivate = c.IsPrivate
                }).ToListAsync();
        }

        public async Task<List<BoardOwnerResultModel>> GetBoards(long userId)
        {
            return await _context.BoardMembers.AsNoTracking()
                .Where(b => b.UserId == userId && b.IsActive && b.Board.IsActive)
                .OrderByDescending(b => b.Board.BoardColumns.SelectMany(y => y.BoardCards).Max(c => (DateTime?)c.CreatedAt))
                .Select(b => new BoardOwnerResultModel { Board = b.Board, IsOwner = b.RoleCode == "OWNER" })
                .ToListAsync();
        }

        public async Task<string> GetBoardTitle(long boardId)
        {
            return await _context.Boards.AsNoTracking()
                .Where(b => b.Id == boardId && b.IsActive)
                .Select(b => b.Title)
                .FirstOrDefaultAsync() ?? "";
        }

        public async Task MoveCard(long userId, long cardId, long newColumnId, int newOrder)
        {
            var card = await _context.BoardCards
                .Where(c => c.Id == cardId && c.IsActive)
                .Select(x => new { x.BoardColumnId, x.BoardColumn.BoardId })
                .FirstOrDefaultAsync();

            if (card == null) return;

            // The max-order read, the shift and the final update form one step; concurrent
            // moves into the same column would otherwise produce duplicate order numbers.
            await InSerializableTransaction(async () =>
            {
                var maxOrder = await _context.BoardCards
                    .Where(c => c.BoardColumnId == newColumnId && c.IsActive)
                    .MaxAsync(x => (int?)x.OrderNo) ?? 0;

                var targetOrder = newOrder;
                if (targetOrder > maxOrder)
                {
                    targetOrder = maxOrder + 1;
                }
                else
                {
                    await _context.BoardCards
                        .Where(c => c.BoardColumnId == newColumnId && c.OrderNo >= targetOrder && c.IsActive)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.OrderNo, x => x.OrderNo + 1));
                }

                await _context.BoardCards
                    .Where(c => c.Id == cardId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.BoardColumnId, newColumnId)
                        .SetProperty(x => x.OrderNo, targetOrder));
            });

            await TouchBoard(card.BoardId);
        }

        public async Task<bool> ValidateBoardWithBoardId(long userId, long boardId)
        {
            var members = await GetCachedBoardMembers(boardId);
            return members?.Any(m => m.UserId == userId) ?? false;
        }

        public async Task<List<BoardMemberResultModel>> GetBoardMembers(long boardId)
        {
            return await _context.BoardMembers.AsNoTracking()
                .Where(bm => bm.BoardId == boardId && bm.IsActive)
                .Select(x => new BoardMemberResultModel { UserId = x.UserId, RoleCode = x.RoleCode, FullName = x.User.FullName, Email = x.User.Email })
                .ToListAsync();
        }

        public async Task<bool> ValidateManageBoard(long userId, long boardId)
        {
            var members = await GetCachedBoardMembers(boardId);
            return members?.Any(m => m.UserId == userId && m.RoleCode == "OWNER") ?? false;
        }

        public async Task DeleteMember(long boardId, long userId)
        {
            await _context.BoardMembers.Where(bc => bc.BoardId == boardId && bc.UserId == userId && bc.IsActive)
                    .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.IsActive, false));
            await _notifier.MemberRemoved(boardId, userId);

            var boardTitle = await GetBoardTitle(boardId);
            await SendNotification(userId, $"You have been removed from board '{boardTitle}'.");

            await TouchBoard(boardId);
        }

        public async Task PromoteToOwner(long boardId, long userId)
        {
            await _context.BoardMembers.Where(bc => bc.BoardId == boardId && bc.UserId == userId && bc.IsActive)
                    .ExecuteUpdateAsync(bc => bc.SetProperty(b => b.RoleCode, "OWNER"));

            var boardTitle = await GetBoardTitle(boardId);
            await SendNotification(userId, $"You have been promoted to OWNER of board '{boardTitle}'.");

            await TouchBoard(boardId);
        }

        public async Task<string?> GetMemberRole(long boardId, long userId)
        {
            return await _context.BoardMembers.AsNoTracking()
                .Where(bm => bm.BoardId == boardId && bm.UserId == userId && bm.IsActive)
                .Select(bm => bm.RoleCode)
                .FirstOrDefaultAsync();
        }

        public async Task<int> CountActiveOwners(long boardId)
        {
            return await _context.BoardMembers.AsNoTracking()
                .CountAsync(bm => bm.BoardId == boardId && bm.IsActive && bm.RoleCode == "OWNER");
        }

        public async Task<bool> IsActiveMember(long boardId, long userId)
        {
            return await _context.BoardMembers.AsNoTracking()
                .AnyAsync(bm => bm.BoardId == boardId && bm.UserId == userId && bm.IsActive);
        }

        public async Task<BoardRefreshResultModel> GetBoardVersion(long boardId)
        {
            var now = _time.LocalNow();
            var lastActivity = await _context.Boards
                .Where(b => b.Id == boardId)
                .Select(b => b.UpdatedAt)
                .FirstOrDefaultAsync();

            return new BoardRefreshResultModel { LastUpdate = lastActivity, Now = now };
        }

        private async Task TouchBoard(long boardId)
        {
            var now = _time.LocalNow();
            await _context.Boards
                .Where(b => b.Id == boardId)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.UpdatedAt, now));

            _cache.Remove($"Board_{boardId}_Members");

            await _notifier.BoardChanged(boardId);
        }

        // EnableRetryOnFailure forbids user transactions outside the execution strategy;
        // running inside it also retries the whole unit on deadlocks.
        private async Task InSerializableTransaction(Func<Task> work)
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await work();
                await tx.CommitAsync();
            });
        }

        private async Task<List<BoardMember>?> GetCachedBoardMembers(long boardId)
        {
            string cacheKey = $"Board_{boardId}_Members";

            if (!_cache.TryGetValue(cacheKey, out List<BoardMember>? members) || members == null)
            {
                members = await _context.BoardMembers
                    .AsNoTracking()
                    .Where(b => b.BoardId == boardId && b.IsActive && b.Board.IsActive)
                    .ToListAsync();

                _cache.Set(cacheKey, members, TimeSpan.FromHours(1));
            }
            return members;
        }

        public async Task UpdateCard(long userId, long cardId, string title, string desc, DateOnly? dueDate, int warningDays, string highlightColor, long assigneeId, DateOnly? startDate, string calendarColor, bool isPrivate)
        {
            var cardInfo = await _context.BoardCards.Where(x => x.Id == cardId)
                .Select(c => new { c.AssigneeUserId, c.BoardColumn.BoardId })
                .FirstOrDefaultAsync();

            var newAssigneeId = assigneeId > 0 ? assigneeId : (long?)null;

            await _context.BoardCards
            .Where(c => c.Id == cardId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Title, title)
                .SetProperty(x => x.Desc, desc)
                .SetProperty(x => x.DueDate, dueDate)
                .SetProperty(x => x.AssigneeUserId, newAssigneeId)
                .SetProperty(x => x.WarningDays, warningDays)
                .SetProperty(x => x.HighlightColor, highlightColor)
                .SetProperty(x => x.StartDate, startDate)
                .SetProperty(x => x.CalendarColor, calendarColor)
                .SetProperty(x => x.IsPrivate, x => x.CreatedBy == userId ? isPrivate : x.IsPrivate)
            );

            if (newAssigneeId.HasValue
                && newAssigneeId.Value != userId
                && newAssigneeId != cardInfo?.AssigneeUserId)
            {
                await SendNotification(newAssigneeId.Value, $"You have been assigned to card '{title}'");
            }

            if (cardInfo != null) await TouchBoard(cardInfo.BoardId);
        }

        public async Task<List<CommentResultModel>> GetComments(long cardId)
        {
            return await _context.BoardCardComments.AsNoTracking()
                .Where(c => c.BoardCardId == cardId && !c.IsDeleted)
                .Select(c => new CommentResultModel
                {
                    Id = c.Id,
                    Message = c.Message,
                    CreatedAt = c.CreatedAt,
                    FullName = c.User.FullName,
                    UserId = c.UserId
                })
                .ToListAsync();
        }

        public async Task<BoardCardComment> AddComment(long userId, long cardId, string message)
        {
            var now = _time.LocalNow();
            var comment = new BoardCardComment
            {
                BoardCardId = cardId,
                CreatedAt = now,
                IsDeleted = false,
                Message = message,
                UserId = userId
            };
            await _context.BoardCardComments.AddAsync(comment);
            await _context.SaveChangesAsync();

            var card = await _context.BoardCards.AsNoTracking()
                .Where(c => c.Id == cardId)
                .Select(c => new { c.AssigneeUserId, c.Title })
                .FirstOrDefaultAsync();

            if (card != null && card.AssigneeUserId.HasValue && card.AssigneeUserId.Value != userId)
            {
                var preview = BuildCommentNotificationPreview(message);
                await SendNotification(
                    card.AssigneeUserId.Value,
                    $"New comment on '{card.Title}': {preview}");
            }

            return comment;
        }

        public async Task DeleteComment(long commentId)
        {
            await _context.BoardCardComments.Where(c => c.Id == commentId && !c.IsDeleted)
                .ExecuteUpdateAsync(c => c.SetProperty(b => b.IsDeleted, true));
        }

        public Task<bool> ValidateComment(long userId, long commentId)
        {
            return _context.BoardCardComments.AnyAsync(c => c.Id == commentId && c.UserId == userId && !c.IsDeleted);
        }

        public async Task UpdateBoardTitle(long boardId, string title)
        {
            await _context.Boards
               .Where(b => b.Id == boardId && b.IsActive)
               .ExecuteUpdateAsync(b => b.SetProperty(x => x.Title, title));
        }

        public async Task<bool> ValidateBoardColumn(long boardId, long columnId)
        {
            return await _context.BoardColumns.AnyAsync(c => c.Id == columnId && c.BoardId == boardId && c.IsActive);
        }

        public async Task<bool> ValidateBoardCard(long boardId, long cardId, long userId)
        {
            return await _context.BoardCards.AnyAsync(c => c.Id == cardId && c.BoardColumn.BoardId == boardId && c.IsActive &&
            (!c.IsPrivate || c.CreatedBy == userId || c.AssigneeUserId == userId));
        }

        public async Task<bool> ValidateBoardComment(long boardId, long commentId)
        {
            return await _context.BoardCardComments.AnyAsync(c => c.Id == commentId && c.BoardCard.BoardColumn.BoardId == boardId && !c.IsDeleted);
        }

        public async Task<bool> ValidateBoardCardWithoutUser(long boardId, long cardId)
        {
            return await _context.BoardCards.AnyAsync(c => c.Id == cardId && c.BoardColumn.BoardId == boardId && c.IsActive);
        }
    }
}