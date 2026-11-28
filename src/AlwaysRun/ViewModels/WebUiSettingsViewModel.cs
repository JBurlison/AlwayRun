using System.Globalization;
using System.IO;
using AlwaysRun.Models;
using AlwaysRun.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlwaysRun.ViewModels;

/// <summary>
/// View model for configuring the internal-network Web UI and MCP server.
/// </summary>
public sealed partial class WebUiSettingsViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _webUiEnabled = true;

    [ObservableProperty]
    private bool _mcpEnabled = true;

    [ObservableProperty]
    private string _portText = AppConfiguration.DefaultWebUiPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _bindAddressesText = string.Empty;

    [ObservableProperty]
    private string _detectedIpsHint = string.Empty;

    [ObservableProperty]
    private string _activeUrlsText = string.Empty;

    [ObservableProperty]
    private string _activeMcpUrlsText = string.Empty;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _hasValidationError;

    public bool? DialogResult { get; private set; }
    public int ResultPort { get; private set; } = AppConfiguration.DefaultWebUiPort;
    public IReadOnlyList<string> ResultBindAddresses { get; private set; } = [];

    public string FirewallCommandHint =>
        $"New-NetFirewallRule -DisplayName \"AlwaysRun Web UI\" -Direction Inbound -Protocol TCP -LocalPort {(int.TryParse(PortText?.Trim(), out var p) && p is >= 1 and <= 65535 ? p : AppConfiguration.DefaultWebUiPort)} -RemoteAddress LocalSubnet -Action Allow";

    public string ClaudeDesktopConfigHint
    {
        get
        {
            var bridgePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AlwaysRun.McpBridge.exe")
                .Replace("\\", "\\\\");
            var endpoint = _primaryMcpEndpoint;
            return $"{{\"mcpServers\":{{\"alwaysrun\":{{\"command\":\"{bridgePath}\",\"args\":[\"{endpoint}\"]}}}}}}";
        }
    }

    private readonly string _primaryMcpEndpoint;

    public event EventHandler<bool>? CloseRequested;

    public WebUiSettingsViewModel(
        bool enabled,
        bool mcpEnabled,
        int port,
        IReadOnlyList<string> bindAddresses,
        IReadOnlyList<string> activeListeningUrls,
        IReadOnlyList<string> activeMcpEndpoints)
    {
        WebUiEnabled = enabled;
        McpEnabled = mcpEnabled;
        PortText = port.ToString(CultureInfo.InvariantCulture);
        BindAddressesText = string.Join(", ", bindAddresses);

        var detected = InternalNetworkGuard.DiscoverLocalInternalIpv4Addresses();
        DetectedIpsHint = $"Detected internal IPs on this host: {string.Join(", ", detected)}";
        ActiveUrlsText = activeListeningUrls.Count > 0
            ? string.Join("  |  ", activeListeningUrls)
            : "Not listening";
        ActiveMcpUrlsText = activeMcpEndpoints.Count > 0
            ? string.Join("  |  ", activeMcpEndpoints)
            : (mcpEnabled ? "Not listening" : "Disabled");
        _primaryMcpEndpoint = activeMcpEndpoints.Count > 0
            ? activeMcpEndpoints[0]
            : $"http://127.0.0.1:{port}/mcp";

        Validate();
    }

    partial void OnWebUiEnabledChanged(bool value) => Validate();

    partial void OnMcpEnabledChanged(bool value) => Validate();

    partial void OnPortTextChanged(string value)
    {
        OnPropertyChanged(nameof(FirewallCommandHint));
        Validate();
    }

    partial void OnBindAddressesTextChanged(string value) => Validate();

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (!Validate())
        {
            return;
        }

        ResultPort = int.Parse(PortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        ResultBindAddresses = ParseBindAddressTokens(BindAddressesText);
        DialogResult = true;
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        DialogResult = false;
        CloseRequested?.Invoke(this, false);
    }

    private bool CanSave() => !HasValidationError;

    private bool Validate()
    {
        if (!int.TryParse(PortText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ||
            port is < AppConfiguration.MinWebUiPort or > AppConfiguration.MaxWebUiPort)
        {
            return SetError($"Port must be a whole number between {AppConfiguration.MinWebUiPort} and {AppConfiguration.MaxWebUiPort}.");
        }

        var tokens = ParseBindAddressTokens(BindAddressesText);
        foreach (var token in tokens)
        {
            if (!InternalNetworkGuard.TryParseAllowedBindIp(token, out _))
            {
                return SetError(
                    $"'{token}' is not an allowed internal IP. Only loopback (127.0.0.1) and private LAN IPs (10.x, 172.16-31.x, 192.168.x, 100.64-127.x) are permitted.");
            }
        }

        ValidationError = null;
        HasValidationError = false;
        SaveCommand.NotifyCanExecuteChanged();
        return true;
    }

    private bool SetError(string message)
    {
        ValidationError = message;
        HasValidationError = true;
        SaveCommand.NotifyCanExecuteChanged();
        return false;
    }

    internal static List<string> ParseBindAddressTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in raw.Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }
}
