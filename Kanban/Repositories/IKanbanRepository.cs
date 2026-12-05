using Kanban.Entities;
using Kanban.Models;

namespace Kanban.Repositories
{
    public interface IKanbanRepository
    {
        Task<List<BoardColumnResultModel>> GetBoardDetail(long boardId, int pageSize = 15);
        Task<List<BoardCardResultModel>> GetMoreCardsForColumn(long columnId, int skipCount, int pageSize = 15);
        Task<BoardRefreshResultModel> GetBoardVersion(long boardId);
        Task<List<BoardOwnerResultModel>> GetBoards(long userId);
        Task<List<CommentResultModel>> GetComments(long cardId);
        Task DeleteComment(long commentId);
        Task<bool> ValidateComment(long userId, long commentId);
        Task WorkInvite(long inviteId, long userId, long boardId, bool isAccepted);
        Task<BoardCardComment> AddComment(long userId, long cardId, string message);
        Task<List<BoardMemberResultModel>> GetBoardMembers(long boardId);
        Task<bool> CheckBoardMembers(long userId, long boardId);
        Task<int> GetBoardMembersCount(long boardId);
        Task<int> GetInviteCountToday(long boardId);
        Task<string> GetBoardTitle(long boardId);
        Task<Board?> GetBoard(long boardId);
        Task<Board> AddBoard(long userId, string title);
        Task<BoardCard> AddCard(long userId, long boardId, long columnId, string title, string desc, DateOnly? dueDate, int warningDays, string highlightColor, long assigneeId, DateOnly? startDate, string calendarColor, bool isPrivate);
        Task UpdateCard(long userId, long cardId, string title, string desc, DateOnly? dueDate, int warningDays, string highlightColor, long assigneeId, DateOnly? startDate, string calendarColor, bool isPrivate);
        Task AddUserToBoard(long userId, long boardId, string roleCode);
        Task MoveCard(long userId, long cardId, long newColumnId, int newOrder);
        Task<bool> ValidateManageBoard(long userId, long boardId);
        Task<bool> ValidateBoardWithBoardId(long userId, long boardId);
        Task<bool> ValidateBoardColumn(long boardId, long columnId);
        Task<bool> ValidateBoardCard(long boardId, long cardId, long userId);
        Task<bool> ValidateBoardCardWithoutUser(long boardId, long cardId);
        Task<bool> ValidateBoardComment(long boardId, long commentId);
        Task DeleteColumn(long columnId);
        Task DeleteBoard(long userId, long boardId);
        Task DeleteCard(long cardId);
        Task DeleteMember(long boardId, long userId);
        Task PromoteToOwner(long boardId, long userId);
        Task<string?> GetMemberRole(long boardId, long userId);
        Task<int> CountActiveOwners(long boardId);
        Task<bool> IsActiveMember(long boardId, long userId);
        Task UpdateBoardTitle(long boardId, string title);
        Task<BoardColumn> AddColumn(long boardId, string title, bool isResultColumn);
        Task UpdateColumn(long boardId, long columnId, string title, bool isResultColumn);
        Task NotifyUser(long userId, string message);
    }
}
