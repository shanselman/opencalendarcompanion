using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace Companion;

// The accounts this app remembers. Each one is a whole data folder of its own: WebView2 profile (cookies,
// sign-in state, the UI's localStorage) and calendar snapshot. Nothing is shared or combined between them;
// the running process opens exactly one, and switching restarts the app on another.
//
// The folders are the list, so there is no index to fall out of step with what is on disk. Account 1 is
// the folder the app used before it could remember more than one, which is what keeps existing users
// signed in. Folders are numbered because an account name does not belong in a path.
internal sealed class AccountProfiles(string root)
{
    public const int Original = 1;
    const string NameFile = "account-name.dat", WebViewFolder = "EBWebView";

    readonly string added = Path.Combine(root, "accounts");
    readonly string activeFile = Path.Combine(root, "active-account");

    public string Folder(int id) => id == Original ? root : Path.Combine(added, id.ToString(CultureInfo.InvariantCulture));

    public IReadOnlyList<int> Ids
    {
        get
        {
            var ids = Directory.Exists(added)
                ? Directory.GetDirectories(added).Select(d => ParseId(Path.GetFileName(d))).OfType<int>().Where(id => id > Original).Order().ToList()
                : [];
            if (ids.Count == 0 || Directory.Exists(Path.Combine(root, WebViewFolder))) ids.Insert(0, Original);
            return ids;
        }
    }

    // The account to open at startup. A missing, damaged or stale choice falls back to one that exists.
    public int Active
    {
        get
        {
            var ids = Ids;
            try
            {
                if (File.Exists(activeFile) && ParseId(File.ReadAllText(activeFile)) is { } id && ids.Contains(id)) return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Couldn't read the selected account: {0}", ex.GetType().Name);
            }
            return ids[0];
        }
    }

    public void Activate(int id) => File.WriteAllText(activeFile, id.ToString(CultureInfo.InvariantCulture));

    public int Add()
    {
        var id = Math.Max(Original, Ids.Max()) + 1;
        Directory.CreateDirectory(Folder(id));
        return id;
    }

    // Only for an account that isn't open. If something still holds a file this throws, the account stays
    // listed and removing it again finishes the job.
    public void Remove(int id)
    {
        if (id != Original)
        {
            Directory.Delete(Folder(id), true);
            return;
        }
        // The original account shares its folder with the other accounts and the diagnostic log.
        foreach (var file in Directory.GetFiles(root).Where(f => Path.GetFileName(f).Contains(".dat", StringComparison.OrdinalIgnoreCase)))
            File.Delete(file);
        var webView = Path.Combine(root, WebViewFolder);
        if (Directory.Exists(webView)) Directory.Delete(webView, true);
    }

    public string Label(int id)
    {
        try
        {
            var path = Path.Combine(Folder(id), NameFile);
            if (File.Exists(path))
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Trace.TraceWarning("Couldn't read an account name: {0}", ex.GetType().Name);
        }
        return $"Account {id}";
    }

    // Kept only so the menu can tell accounts apart, encrypted like the calendar snapshot. Null forgets it.
    public void SetName(int id, string? name)
    {
        try
        {
            var path = Path.Combine(Folder(id), NameFile);
            if (name == null) File.Delete(path);
            else if (Label(id) != name)
                File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(name), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Trace.TraceWarning("Couldn't save an account name: {0}", ex.GetType().Name);
        }
    }

    // Windows single sign-on would silently sign an added account in as the PC's own work account, so only
    // the original account uses it.
    public Task<CoreWebView2Environment> OpenAsync(int id) => CoreWebView2Environment.CreateAsync(null, Folder(id),
        new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = id == Original });

    static int? ParseId(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id >= Original
        && id.ToString(CultureInfo.InvariantCulture) == text ? id : null;
}
