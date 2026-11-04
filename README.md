# AlwaysRun

A Windows desktop application that monitors and automatically restarts your applications, scripts, and batch files.

## Features

- **Auto-start on Windows login** - Launches automatically when you log in, through a Task Scheduler logon task that runs with highest privileges (Windows does not start elevated apps from the Registry Run key)
- **Process monitoring** - Monitors managed processes and automatically restarts them if they exit
- **Multiple file types** - Supports executables (`.exe`), PowerShell scripts (`.ps1`), and batch files (`.bat`, `.cmd`)
- **Configurable restart delay** - Set custom initial delay per application before restart (with exponential backoff on repeated failures)
- **Pause/Resume** - Pause monitoring on individual applications (e.g., for updates) and resume when ready
- **Global restart pause** - Suspend all automatic restarts without stopping processes that are already running
- **Scheduled restarts** - Restart an item at a recurring interval by force-killing it, running a graceful command, or sending Ctrl+C followed by Y and Enter
- **System tray** - Minimizes to system tray; double-click to restore
- **Per-app settings** - Arguments, working directory, PowerShell execution policy bypass

## Screenshots

The main window displays all managed applications with their status, last start/exit times, and exit codes.

## Requirements

- Windows 10/11
- .NET 10.0 Runtime (or self-contained build)

## Installation

### Option 1: Framework-dependent (smaller size, requires .NET runtime)
```powershell
dotnet publish src/AlwaysRun/AlwaysRun.csproj -c Release -r win-x64 --self-contained false -o publish
```

### Option 2: Self-contained (larger size, no runtime required)
```powershell
dotnet publish src/AlwaysRun/AlwaysRun.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish-standalone
```

## Usage

### Adding an Application

1. Click **Add** in the toolbar
2. Browse to select an executable, PowerShell script, or batch file
3. Set a display name and optional arguments
4. Configure the restart delay (default: 2 seconds)
5. Optionally enable scheduled restart, choose an interval (24 hours for daily), and choose `ForceKill`, `GracefulCommand`, or `CtrlCThenY`
6. For `GracefulCommand`, enter the command that asks the application to exit; a 30-second force-kill fallback applies
7. For PowerShell scripts, optionally enable "Bypass execution policy"
8. Click **Save**

### Managing Applications

| Action | Description |
|--------|-------------|
| **Start** | Manually start a stopped application |
| **Stop** | Stop a running application |
| **Pause** | Pause monitoring (won't auto-restart) |
| **Resume** | Resume monitoring and start the application |
| **Edit** | Modify application settings |
| **Remove** | Remove from monitoring |

### Restart Behavior

When a monitored application exits:
1. Waits for the configured restart delay (per-app setting)
2. Attempts to restart
3. If it crashes again quickly, applies exponential backoff (2x delay each time, max 5 minutes, or the configured delay if that is longer)
4. If the app runs healthy for 60+ seconds, the backoff resets

### Settings

- **Start with Windows** - Toggle auto-start on login (creates or removes the `AlwaysRun (<user name>)` scheduled task; an entry left in the Run key by older versions is migrated automatically)
- **Exit on close** - When unchecked, closing the window minimizes to system tray
- **Pause automatic restarts** - Leaves current processes running, suppresses crash and scheduled restarts, and starts missing non-paused items when unchecked

## Configuration

Configuration is stored at:
```
%APPDATA%\AlwaysRun\config.json
```

Logs are stored at:
```
%APPDATA%\AlwaysRun\logs\
```

## Building from Source

```powershell
# Clone the repository
git clone https://github.com/JBurlison/AlwayRun.git
cd AlwayRun

# Build
dotnet build AlwaysRun.sln

# Run the application
dotnet run --project src/AlwaysRun
```

## Project Structure

```
AlwaysRun/
├── src/AlwaysRun/           # Main WPF application
│   ├── Models/              # Data models and DTOs
│   ├── Services/            # Business logic services
│   ├── ViewModels/          # MVVM view models
│   ├── Views/               # WPF XAML views
│   └── Infrastructure/      # Helpers and utilities
└── .doc/                    # Specifications and documentation
```

## Technology Stack

- .NET 10.0
- WPF (Windows Presentation Foundation)
- CommunityToolkit.Mvvm (MVVM framework)
- Serilog (structured logging)

## License

MIT License

## Contributing

Contributions are welcome! Please feel free to submit a Pull Request.
