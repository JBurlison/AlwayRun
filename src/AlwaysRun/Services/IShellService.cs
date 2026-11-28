using AlwaysRun.Infrastructure;

namespace AlwaysRun.Services;

/// <summary>
/// Abstraction for shell operations like opening file locations and local Web UI URLs.
/// </summary>
public interface IShellService
{
    /// <summary>
    /// Opens the containing folder for the specified file in Windows Explorer.
    /// </summary>
    Result OpenFileLocation(string filePath);

    /// <summary>
    /// Opens an HTTP/HTTPS URL in the default browser.
    /// </summary>
    Result OpenUrl(string url);
}
