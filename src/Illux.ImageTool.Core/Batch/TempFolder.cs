using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Illux.ImageTool.Runtime;

namespace Illux.ImageTool.Batch;

/// <summary>
/// The temporary folder <see cref="FileProcessor"/> writes into, next to the destination (R46).
/// It is created in one step with a protected ACL: only SYSTEM, Administrators and the account running the tool may
/// change the folder, so nobody else can add a link or a file to it. Files created in it get the permissions they would
/// get in the output folder itself (its "files" entries are copied as inherit-only), so an output keeps the output
/// folder's permissions after it is moved into place. The watcher (SYSTEM) only removes an old temp folder that still
/// looks like this, and never follows a link while doing so.
/// On macOS only the command-line tool uses it (as the user who runs it): the folder is created with mode 0700 (only that
/// account may enter or change it) and old ones are never removed automatically. The macOS watched folders do not use it
/// at all: the folders job stages each file in its private <c>folder-work/</c> and renames the result into Out
/// (<see cref="FileProcessor"/>, V15 and final review C2), so no temporary folder is ever made in Out there.
/// </summary>
internal static class TempFolder
{
    /// <summary>rwx for the owner only (macOS).</summary>
    internal const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const FileSystemRights GenericAll = (FileSystemRights)0x10000000;
    private const FileSystemRights GenericExecute = (FileSystemRights)0x20000000;
    private const FileSystemRights GenericWrite = (FileSystemRights)0x40000000;
    private const FileSystemRights GenericRead = unchecked((FileSystemRights)0x80000000);

    /// <summary>Rights that let a principal add, remove, rename or re-permission entries of a folder.</summary>
    [SupportedOSPlatform("windows")]
    private const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership | GenericWrite | GenericAll;

    /// <summary>
    /// Windows: creates the folder with the protected ACL. On a network share, or when that is not possible (for example
    /// the output folder's permissions cannot be read), it is created as an ordinary folder, which the watcher then never
    /// removes. macOS: creates it with mode 0700.
    /// </summary>
    public static void Create(string path)
    {
        if (OperatingSystem.IsWindows()) CreateWindows(path);
        else CreateUnix(path);
    }

    /// <summary>
    /// The output folder as usual; the temp folder itself with mode 0700 (a umask can only take bits away). No chmod
    /// afterwards: it would follow a link, and the caller checks for one right after (R44).
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void CreateUnix(string path)
    {
        var outputFolder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(outputFolder);
        Directory.CreateDirectory(path, OwnerOnly);
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindows(string path)
    {
        var outputFolder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(outputFolder);
        // On a file server this account can be known under another identity (a local account of the Script Runner
        // machine, for example), so a folder only "this account" may change can lock the tool out of its own folder. It
        // inherits the output folder's permissions instead, which already let this account write; the watcher leaves it alone.
        if (IsOnNetwork(outputFolder))
        {
            Directory.CreateDirectory(path);
            return;
        }
        try
        {
            new DirectoryInfo(path).Create(CreateSecurity(outputFolder));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            Directory.CreateDirectory(path);
        }
    }

    /// <summary>True when <paramref name="path"/> is on a network share: a UNC path or a mapped network drive.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsOnNetwork(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || full.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            return true;
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) full = full[4..];
        else if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (full.Length < 2 || full[1] != ':' || !char.IsAsciiLetter(full[0])) return false;
        try
        {
            return new DriveInfo(full[..1]).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Null when <paramref name="folder"/> looks like a folder made by <see cref="Create"/>, otherwise why not.</summary>
    [SupportedOSPlatform("windows")]
    public static string? WhyNotOurs(DirectoryInfo folder)
    {
        folder.Refresh();
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "it is a link";

        var security = folder.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !IsTrusted(owner))
            return $"it is owned by {owner?.Value ?? "nobody"}, not by SYSTEM, Administrators or this account";
        if (!security.AreAccessRulesProtected) return "its permissions are inherited from the output folder";

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
            if ((rule.FileSystemRights & WriteRights) != 0 && !IsTrusted((SecurityIdentifier)rule.IdentityReference))
                return $"{rule.IdentityReference.Value} may change it";
        }
        return null;
    }

    /// <summary>
    /// Deletes <paramref name="root"/> depth first without following links: a link is removed itself and never entered,
    /// and each entry's attributes are read again right before it is deleted. Throws <see cref="IOException"/> (leaving
    /// the rest) when a folder on the way has become a link.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void DeleteTree(string root)
    {
        DeleteContents(root, root);
        ThrowIfLinkOnTheWay(root, root);
        Directory.Delete(root, recursive: false);
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteContents(string root, string folder)
    {
        ThrowIfLinkOnTheWay(root, folder);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                DeleteContents(root, entry);
                attributes = File.GetAttributes(entry);
            }

            ThrowIfLinkOnTheWay(root, folder);
            if (attributes.HasFlag(FileAttributes.Directory))
                Directory.Delete(entry, recursive: false); // removes a junction or folder link itself, never its target
            else
                File.Delete(entry); // removes a file link itself
        }
    }

    /// <summary>Every folder from <paramref name="root"/> down to <paramref name="folder"/> must still be a real folder.</summary>
    [SupportedOSPlatform("windows")]
    private static void ThrowIfLinkOnTheWay(string root, string folder)
    {
        for (var current = folder; ; current = Path.GetDirectoryName(current)!)
        {
            LinkGuard.ThrowIfLinkedFolder(current);
            if (current.Length <= root.Length) return;
        }
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity CreateSecurity(string outputFolder)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in TrustedSids())
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        // What a file created directly in the output folder would get, for files only.
        var outputRules = new DirectoryInfo(outputFolder).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(true, true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in outputRules)
        {
            if (!rule.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit)) continue;
            var rights = Specific(rule.FileSystemRights);
            if (rights == 0) continue;
            security.AddAccessRule(new FileSystemAccessRule(
                rule.IdentityReference, rights, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, rule.AccessControlType));
        }
        return security;
    }

    /// <summary>Maps generic rights (common on inherit-only entries) to the file rights they stand for.</summary>
    [SupportedOSPlatform("windows")]
    private static FileSystemRights Specific(FileSystemRights rights)
    {
        var result = rights & FileSystemRights.FullControl;
        if (rights.HasFlag(GenericRead)) result |= FileSystemRights.Read | FileSystemRights.Synchronize;
        if (rights.HasFlag(GenericWrite)) result |= FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
        if (rights.HasFlag(GenericExecute)) result |= FileSystemRights.ExecuteFile | FileSystemRights.ReadAttributes | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
        if (rights.HasFlag(GenericAll)) result |= FileSystemRights.FullControl;
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrusted(SecurityIdentifier sid) => TrustedSids().Contains(sid);

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier[] TrustedSids()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return
        [
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            identity.User!,
        ];
    }
}
