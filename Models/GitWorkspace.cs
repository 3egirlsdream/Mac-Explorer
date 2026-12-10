namespace MacExplorer.Models;

/// <summary>One managed repository with the state of its working tree and upstream branch.</summary>
public sealed record GitRepositorySummary(
    string Root,
    string Name,
    string Branch,
    int Ahead,
    int Behind,
    IReadOnlyList<GitPathState> Changes,
    bool HasRemote,
    bool IsMissing,
    bool IsLocked,
    string? Error,
    DateTimeOffset LastUpdated,
    bool IsPinned)
{
    public int ChangeCount => Changes.Count;
    public bool HasChanges => Changes.Count > 0;
    public bool IsClean => Changes.Count == 0;
    public bool HasConflicts => Changes.Any(change => change.IsConflicted);
    public bool HasSync => Ahead > 0 || Behind > 0;
    public bool HasAhead => Ahead > 0;
    public bool HasBehind => Behind > 0;
    public bool IsUnavailable => IsMissing || IsLocked || Error != null;
    public bool IsAvailable => !IsUnavailable;
    public bool ShowCleanDot => IsClean && IsAvailable;
    public string BadgeText => HasConflicts ? "!" : Changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public bool HasBadge => HasConflicts || Changes.Count > 0;
    public string BranchText => Branch.Length == 0 ? "—" : Branch;
    public string AheadText => "↑" + Ahead.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string BehindText => "↓" + Behind.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public int StagedCount => Changes.Count(change => change.HasStaged);
    public int UnstagedCount => Changes.Count(change => !change.IsUntracked && change.HasUnstaged);
    public int UntrackedCount => Changes.Count(change => change.IsUntracked);

    public static GitRepositorySummary Unavailable(string root, bool missing, bool locked, string? error) => new(
        root, RepositoryName(root), string.Empty, 0, 0, [], false, missing, locked, error, DateTimeOffset.Now, false);

    public static string RepositoryName(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? root : name;
    }
}

/// <summary>A repository found by a scan but not yet added to the workspace.</summary>
public sealed record GitRepositoryScanItem(string Root, string Name, string? Branch);

/// <summary>Result summary for the batch pull action.</summary>
public sealed record GitPullAllResult(int Updated, int Unchanged, int Failed);

/// <summary>A file touched by one commit.</summary>
public sealed record GitCommitFile(string Path, char Status, string? OriginalPath = null)
{
    public string Name => Path.Length == 0 ? Path : System.IO.Path.GetFileName(Path.TrimEnd('/'));
    public string Directory
    {
        get
        {
            var normalized = Path.TrimEnd('/');
            var index = normalized.LastIndexOfAny(['/', '\\']);
            return index > 0 ? normalized[..index] : string.Empty;
        }
    }

    public string StatusText => Status is 'A' or 'C' ? "A" : Status is 'D' ? "D"
        : Status is 'R' ? "R" : Status is 'U' ? "U" : "M";
}

/// <summary>A single row in the staged or unstaged change list.</summary>
public sealed record GitChangeEntry(string Root, GitPathState State, bool Staged)
{
    public string Path => State.Path;
    public string FullPath => System.IO.Path.Combine(Root, State.Path);
    public bool IsUntracked => State.IsUntracked;
    public bool IsConflicted => State.IsConflicted;
    public bool IsDeleted => (Staged ? State.Index : State.WorkTree) == 'D';
    public bool IsRenamed => State.Index is 'R' or 'C' || State.WorkTree is 'R' or 'C';
    public bool CanDiscard => !Staged && !IsUntracked && !IsConflicted;
    public bool CanStage => !Staged && !IsConflicted;
    public string Name
    {
        get
        {
            var normalized = Path.TrimEnd('/');
            var index = normalized.LastIndexOf('/');
            return index >= 0 ? normalized[(index + 1)..] : normalized;
        }
    }

    public string Directory
    {
        get
        {
            var normalized = Path.TrimEnd('/');
            var index = normalized.LastIndexOf('/');
            return index > 0 ? normalized[..index] : string.Empty;
        }
    }

    public string StatusText
    {
        get
        {
            if (IsConflicted) return "!";
            if (IsUntracked) return "U";
            var code = Staged ? State.Index : State.WorkTree;
            return code switch
            {
                'A' or 'C' => "A",
                'D' => "D",
                'R' => "R",
                'M' => "M",
                'T' => "M",
                _ => "M"
            };
        }
    }

    public string StatusClass => StatusText switch
    {
        "A" => "added",
        "D" => "deleted",
        "R" => "renamed",
        "U" => "untracked",
        "!" => "conflict",
        _ => "modified"
    };

    public bool IsAddedStatus => StatusText == "A";
    public bool IsDeletedStatus => StatusText == "D";
    public bool IsRenamedStatus => StatusText == "R";
    public bool IsUntrackedStatus => StatusText == "U";
    public bool IsConflictStatus => StatusText == "!";
    public bool IsModifiedStatus => StatusText == "M";
}
