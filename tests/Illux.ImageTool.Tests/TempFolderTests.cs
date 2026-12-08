using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Illux.ImageTool.Batch;
using Illux.ImageTool.Options;
using ImageMagick;

namespace Illux.ImageTool.Tests;

/// <summary>The temporary folder FileProcessor writes into (R46).</summary>
public sealed class TempFolderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-tempfolder-" + Guid.NewGuid().ToString("N"));

    public TempFolderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Out => Path.Combine(_dir, "Out");

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Create_ProtectedAcl_OnlySystemAdministratorsAndThisAccountHaveAccessToTheFolder()
    {
        var temp = Path.Combine(Out, FileProcessor.TempPrefix + Guid.NewGuid().ToString("N"));

        TempFolder.Create(temp);

        var security = new DirectoryInfo(temp).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var onFolder = rules.Where(r => !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)).ToList();
        using var me = WindowsIdentity.GetCurrent();
        string[] expected =
        [
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            me.User!.Value,
        ];
        Assert.Equal(expected.Order(), onFolder.Select(r => r.IdentityReference.Value).Order());
        Assert.All(onFolder, r =>
        {
            Assert.Equal(AccessControlType.Allow, r.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, r.FileSystemRights);
            Assert.False(r.IsInherited);
        });
        // Every other entry only reaches files created inside (so they get the output folder's permissions).
        Assert.All(rules.Except(onFolder), r => Assert.Equal(InheritanceFlags.ObjectInherit, r.InheritanceFlags));
        Assert.Null(TempFolder.WhyNotOurs(new DirectoryInfo(temp)));
    }

    [WindowsTheory]
    [InlineData(@"\\server\share\Out\.illux-tmp-1")]
    [InlineData(@"\\?\UNC\server\share\Out\.illux-tmp-1")]
    [InlineData(@"\\.\UNC\server\share\Out\.illux-tmp-1")]
    [SupportedOSPlatform("windows")]
    public void IsOnNetwork_UncPath_IsTrue(string path) => Assert.True(TempFolder.IsOnNetwork(path));

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void IsOnNetwork_LocalFolder_IsFalse()
    {
        Assert.False(TempFolder.IsOnNetwork(Path.Combine(Out, "x")));
        Assert.False(TempFolder.IsOnNetwork(@"\\?\" + Path.Combine(Out, "x")));
    }

    /// <summary>
    /// On a file server the running account can be known under another identity (a local account on the Script Runner
    /// machine, for example), so a folder that only "this account" may change locked the tool out of its own folder
    /// ("Access to the path '...\.illux-tmp-...\file.pdf' is denied" in an AE output folder on \\server\share).
    /// </summary>
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Create_OnANetworkShare_KeepsTheOutputFolderPermissions()
    {
        Directory.CreateDirectory(Out);
        var share = @"\\localhost\" + Out[0] + "$" + Out[2..];
        if (!Directory.Exists(share)) return; // the administrative share is not reachable on this machine
        var temp = Path.Combine(share, FileProcessor.TempPrefix + Guid.NewGuid().ToString("N"));

        TempFolder.Create(temp);

        Assert.False(new DirectoryInfo(temp).GetAccessControl().AreAccessRulesProtected);
        File.WriteAllText(Path.Combine(temp, "a.txt"), "x");
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WhyNotOurs_OrdinaryFolder_IsNotOurs()
    {
        var planted = Directory.CreateDirectory(Path.Combine(_dir, FileProcessor.TempPrefix + "planted"));

        Assert.NotNull(TempFolder.WhyNotOurs(planted));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task Output_HasTheSamePermissionsAsAFileCreatedInOut()
    {
        var input = TestImages.Write(Path.Combine(_dir, "In"), "a.jpg", 60, 40, ColorSpace.sRGB, 8, 200);
        Directory.CreateDirectory(Out);
        var reference = Path.Combine(Out, "reference.txt");
        File.WriteAllText(reference, "x");

        var result = await FileProcessor.ProcessAsync(input, Out, ProcessingOptions.Default, NamePolicy.Overwrite,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None);

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal(Rules(reference), Rules(Path.Combine(Out, "a.jpg")));
    }

    [MacFact]
    [SupportedOSPlatform("macos")]
    public void Create_OnMac_OnlyTheOwnerMayEnterOrChangeTheFolder()
    {
        var temp = Path.Combine(Out, FileProcessor.TempPrefix + Guid.NewGuid().ToString("N"));

        TempFolder.Create(temp);

        Assert.True(Directory.Exists(temp));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(temp));
    }

    [MacFact]
    public async Task Output_OnMac_IsWrittenAndTheTempFolderIsGone()
    {
        var input = TestImages.Write(Path.Combine(_dir, "In"), "a.jpg", 60, 40, ColorSpace.sRGB, 8, 200);

        var result = await FileProcessor.ProcessAsync(input, Out, ProcessingOptions.Default, NamePolicy.Overwrite,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None);

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal(["a.jpg"], Directory.GetFileSystemEntries(Out).Select(Path.GetFileName));
    }

    [SupportedOSPlatform("windows")]
    private static string[] Rules(string file) =>
        new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => $"{r.IdentityReference.Value} {r.AccessControlType} {(int)r.FileSystemRights:X}")
            .Order()
            .ToArray();
}
