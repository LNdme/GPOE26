using Cours.Model;
using Cours.Helpers;
using GPOE26.Workspaces.Abstractions;

namespace Cours.Service;

public static class CourseImageAccessRules
{
    public static bool IsOwnedInWorkspace(Course? course, Guid userId, WorkspaceTokenContext workspace) =>
        course is not null && course.OwnerId == userId && course.IsInWorkspace(workspace);

    public static bool BelongsToCourse(Course course, Guid folderId) =>
        course.Id == folderId || course.Sources.Any(source => source.Id == folderId);
}
