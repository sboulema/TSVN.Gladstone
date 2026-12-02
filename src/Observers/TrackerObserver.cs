using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.ProjectSystem.Query;
using System.Collections.Concurrent;
using System.Diagnostics;
using TSVN.Helpers;

namespace TSVN.Observers;

#pragma warning disable VSEXTPREVIEW_PROJECTQUERY_TRACKING

/// <summary>
/// Mirrors file operations done in Visual Studio (add, rename, remove) to Subversion.
/// </summary>
/// <param name="commandHelper">Helper used to run TortoiseSVN and svn commands.</param>
/// <param name="extensibility">The extensibility object, used to read options.</param>
/// <param name="cancellationToken">A token to cancel the work started by this observer.</param>
public class TrackerObserver(
    CommandHelper commandHelper,
    VisualStudioExtensibility extensibility,
    CancellationToken cancellationToken) : IObserver<IQueryTrackUpdates<IFileSnapshot>>
{
    private static readonly TimeSpan IgnoreWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Paths that this extension is changing itself, with the time until which events for them are ignored.
    /// Shared between all observers because there is one observer per project.
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> IgnoredPaths = new(StringComparer.OrdinalIgnoreCase);

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void OnNext(IQueryTrackUpdates<IFileSnapshot> value)
    {
        foreach (var fileUpdate in value.Updates)
        {
            _ = SafeProcessFileUpdate(fileUpdate);
        }
    }

    /// <summary>
    /// Processes a file update and logs any exception instead of losing it in a fire-and-forget task.
    /// </summary>
    /// <param name="fileUpdate">The update to process.</param>
    private async Task SafeProcessFileUpdate(ItemUpdate<IFileSnapshot> fileUpdate)
    {
        try
        {
            await ProcessFileUpdate(fileUpdate);
        }
        catch (Exception e)
        {
            LogHelper.Log(exception: e);
        }
    }

    /// <summary>
    /// Mirrors a single file update to Subversion, according to the options.
    /// </summary>
    /// <remarks>
    /// Events for paths that this extension is changing itself are ignored.
    /// Without that, the temporary file move used for a rename raises new add and remove events,
    /// which in turn trigger confusing prompts such as TortoiseSVN's "Force removal".
    /// </remarks>
    /// <param name="fileUpdate">The update to process.</param>
    private async Task ProcessFileUpdate(ItemUpdate<IFileSnapshot> fileUpdate)
    {
        var currentPath = fileUpdate.Current?.Path;
        var previousPath = GetFileUpdatePreviousPath(fileUpdate);

        if (IsIgnored(currentPath, previousPath))
        {
            return;
        }

        var options = await OptionsHelper.GetOptions(extensibility, cancellationToken);

        if (options.OnItemAddedAddToSVN &&
            fileUpdate.UpdateType == UpdateType.Added &&
            !string.IsNullOrEmpty(currentPath))
        {
            // Already versioned, for example a file that is moved back by a rename
            if (await IsVersioned(currentPath))
            {
                return;
            }

            await commandHelper.RunTortoiseSvnCommand(currentPath, "add");
        }
        else if (options.OnItemRenamedRenameInSVN &&
            fileUpdate.UpdateType == UpdateType.Updated &&
            !string.IsNullOrEmpty(currentPath))
        {
            // File was not renamed
            if (string.IsNullOrEmpty(previousPath) || currentPath == previousPath)
            {
                return;
            }

            // An unversioned file has nothing to rename in SVN
            if (!await IsVersioned(previousPath))
            {
                return;
            }

            await RenameInSvn(previousPath, currentPath);
        }
        else if (options.OnItemRemovedRemoveFromSVN &&
            fileUpdate.UpdateType == UpdateType.Removed &&
            !string.IsNullOrEmpty(previousPath))
        {
            // Only remove versioned files, TortoiseSVN prompts for a forced removal otherwise
            if (!await IsVersioned(previousPath))
            {
                return;
            }

            await commandHelper.RunTortoiseSvnCommand(previousPath, "remove");
        }
    }

    /// <summary>
    /// Renames a file in Subversion after it has already been renamed on disk.
    /// </summary>
    /// <remarks>
    /// <c>svn mv</c> needs the file at its old location, so the file is moved back temporarily.
    /// If Subversion does not complete the move, the rename is restored on disk.
    /// </remarks>
    /// <param name="previousPath">The old path of the file.</param>
    /// <param name="currentPath">The new path of the file.</param>
    private async Task RenameInSvn(string previousPath, string currentPath)
    {
        Ignore(previousPath, currentPath);

        try
        {
            // Temporarily rename the new file to the old file
            File.Move(currentPath, previousPath);

            // So that we can svn rename it properly
            await commandHelper.StartProcess(
                FileHelper.GetSvnExec(),
                $"mv \"{previousPath}\" \"{currentPath}\"",
                cancellationToken);
        }
        finally
        {
            // svn did not complete the move, so give the user their rename back
            if (File.Exists(previousPath) && !File.Exists(currentPath))
            {
                File.Move(previousPath, currentPath);
            }

            // Events for the moves above arrive asynchronously, so extend the window from now
            Ignore(previousPath, currentPath);
        }
    }

    /// <summary>
    /// Checks whether a path is under version control, also when the file is missing on disk.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <returns><see langword="true"/> when <c>svn info</c> knows the path.</returns>
    private async Task<bool> IsVersioned(string path)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FileHelper.GetSvnExec(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("info");
        startInfo.ArgumentList.Add("--show-item");
        startInfo.ArgumentList.Add("kind");
        startInfo.ArgumentList.Add(path);

        using var proc = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start svn.exe");

        var errorTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        _ = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
        _ = await errorTask;

        await proc.WaitForExitAsync(cancellationToken);

        return proc.ExitCode == 0;
    }

    /// <summary>
    /// Ignores events for the given paths for a short time.
    /// </summary>
    /// <param name="paths">The paths this extension is about to change.</param>
    private static void Ignore(params string[] paths)
    {
        var now = DateTime.UtcNow;

        IgnoredPaths
            .Where(item => item.Value <= now)
            .ToList()
            .ForEach(item => IgnoredPaths.TryRemove(item.Key, out _));

        foreach (var path in paths)
        {
            IgnoredPaths[path] = now.Add(IgnoreWindow);
        }
    }

    /// <summary>
    /// Whether an event for any of the given paths should be ignored.
    /// </summary>
    /// <param name="paths">The paths of the event. Empty paths are skipped.</param>
    /// <returns><see langword="true"/> when one of the paths is currently being changed by this extension.</returns>
    private static bool IsIgnored(params string?[] paths)
        => paths
            .Where(path => !string.IsNullOrEmpty(path))
            .Any(path => IgnoredPaths.TryGetValue(path!, out var until) && until > DateTime.UtcNow);

    private static string GetFileUpdatePreviousPath(ItemUpdate<IFileSnapshot> fileUpdate)
    {
        if (fileUpdate.PreviousId == null)
        {
            return string.Empty;
        }

        fileUpdate.PreviousId.TryGetValue("SourceItemName", out var sourceItemName);
        fileUpdate.PreviousId.TryGetValue("ProjectPath", out var projectPath);

        var projectDirectory = Path.GetDirectoryName(projectPath);

        if (string.IsNullOrEmpty(sourceItemName) ||
            string.IsNullOrEmpty(projectPath) ||
            string.IsNullOrEmpty(projectDirectory))
        {
            return string.Empty;
        }

        return Path.Combine(projectDirectory, sourceItemName);
    }
}

#pragma warning restore VSEXTPREVIEW_PROJECTQUERY_TRACKING