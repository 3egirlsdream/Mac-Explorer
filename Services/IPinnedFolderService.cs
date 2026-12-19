using MacExplorer.Models;

namespace MacExplorer.Services;

public interface IPinnedFolderService
{
    event EventHandler? Changed;
    Task<IReadOnlyList<PinnedFolder>> GetAllAsync();
    Task<IReadOnlyList<PinnedFolderGroup>> GetGroupsAsync();
    Task<int> CreateGroupAsync(string name);
    Task RenameGroupAsync(int groupId, string name);
    Task DeleteGroupAsync(int groupId);
    Task PinAsync(string folderPath, string displayName, int groupId = 0);
    Task PinAtAsync(string folderPath, string displayName, int groupId, int? anchorId, bool afterAnchor);
    Task UnpinAsync(string folderPath, int groupId = 0);
    Task<bool> IsPinnedAsync(string folderPath, int groupId = 0);
    Task UpdateFolderPathAsync(string oldPath, string newPath, string newDisplayName);
    Task MoveAsync(int pinId, int sourceGroupId, int targetGroupId, int? anchorId, bool afterAnchor);
    Task MoveGroupAsync(int groupId, int? anchorGroupId, bool afterAnchor);
    Task ReorderAsync(IReadOnlyList<string> orderedFolderPaths, int groupId = 0);
}
