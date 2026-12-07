# UE4 Dev Launcher

A small, open-source WPF launcher shell for local Unreal Engine 4 projects and indie builds.
It manages a local game install (executable, launch arguments, player name) and can run an
embedded localhost mock HTTP API so you can playtest and develop without an internet connection.

- .NET 8, WPF, strict MVVM, no third-party packages
- Windows only (`net8.0-windows`)

## Features

- Pick a game `.exe` (file picker) or an install folder (auto-detects the executable)
- Saved settings: executable path, display name, custom launch arguments, mock API port, auto-start toggle
- Launch / Stop with graceful close, then forced termination of the process tree
- Live console showing launcher events, mock API requests and the game's stdout/stderr
- Optional mock API on `http://127.0.0.1:{port}` with `/health`, `/auth/token` and `/profile`

## Requirements

- Windows 10 or 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## Build and run

```powershell
dotnet build -c Release
dotnet run -c Release

# Self-contained-free publish (requires the .NET 8 Desktop Runtime on the target machine)
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

Settings are stored in `%LocalAppData%\GameLauncher\config.json`. A corrupt file is renamed to
`config.json.corrupt` and defaults are loaded.

## How the game talks to the launcher

The launcher sets these environment variables for the game process:

| Variable | Value |
| --- | --- |
| `LAUNCHER_DISPLAY_NAME` | The display name from the UI |
| `LAUNCHER_API_URL` | Base URL of the mock API, for example `http://127.0.0.1:8080` (only set while the API is running) |

`CustomLaunchArgs` is passed to the game unchanged, so UE4 flags such as `-windowed -ResX=1280 -log` work as usual.

### Packaged UE4 builds

A packaged UE4 game usually contains a small root `Game.exe` that starts the real
`Game\Binaries\Win64\Game-Win64-Shipping.exe` and exits. The launcher monitors the process it starts,
so select the `-Win64-Shipping.exe` (or your development executable) to have Stop and exit detection
track the actual game.

## Mock API

| Route | Default response |
| --- | --- |
| `GET /health` | `{ "status": "ok", ... }` |
| `* /auth/token` | A fresh fake bearer token |
| `* /profile` | A profile using the configured display name |
| anything else | `404 { "error": "not_found" }` |

Routes match the path only (query strings are ignored), case-insensitively. The listener binds to
`127.0.0.1` only, so it needs no administrator rights and is not reachable from other machines.

### Customizing responses without code

Create `%LocalAppData%\GameLauncher\mock-routes.json`. It is read every time the server starts and
overrides code-registered routes:

```json
{
  "/profile": { "status": 200, "body": { "id": "dev-1", "displayName": "Tester", "level": 42 } },
  "/inventory": { "body": { "items": ["sword", "shield"] } },
  "/auth/token": { "status": 503, "body": { "error": "auth_offline" } }
}
```

`status` is optional (default 200). `body` can be any JSON value. Invalid entries are skipped and logged.

## Architecture Guide

```
Views  ->  ViewModels  ->  Services  ->  Models
```

Dependencies only point to the right. Services never reference views or view models.

| Layer | Files | Responsibility |
| --- | --- | --- |
| Models | `LauncherConfig` | Plain persisted settings |
| Services | `ConfigService` | JSON load/save with atomic writes |
| | `LocalApiService` | `HttpListener` mock server, routing dictionary, clean shutdown |
| | `GameProcessService` | Validates the exe, starts the mock API, launches and monitors the process, stops it |
| ViewModels | `MainWindowViewModel` | State, commands, console log. Dialogs are injected as delegates |
| Views | `MainWindow` | XAML bindings, dialogs, console auto-scroll |
| Composition root | `App.xaml.cs` | Creates services and the view model, disposes everything on exit |

Every service has an interface (`IConfigService`, `ILocalApiService`, `IGameProcessService`) so you can swap
or fake them in tests. Events from services arrive on background threads; the view model marshals them to the
UI thread through the dispatcher.

### Shutdown behavior

`App.OnExit` disposes the view model, which saves settings and disposes `GameProcessService`. That kills the
running game (the mock API it depends on is going away) and disposes `LocalApiService`, which cancels the accept
loop, stops and closes the `HttpListener` (releasing the port) and waits briefly for the loop to finish.
`LocalApiService.Dispose` is idempotent, and `App` calls it again as a safety net.

### Add a new mock API route (code)

In `LocalApiService.RegisterDefaultRoutes()` (or from any code holding an `ILocalApiService`):

```csharp
// Fixed response
RegisterStaticRoute("/inventory", "{ \"items\": [\"sword\", \"shield\"] }");

// Dynamic response based on the request
RegisterRoute("/echo", request => Json(200, new
{
    method = request.HttpMethod,
    query = request.QueryString.ToString()
}));
```

Handlers return a `MockResponse(statusCode, json)`. Exceptions thrown by a handler become a `500` response and a
console log line. To make a route's data depend on launcher settings, add a field set in `Start(...)`, as
`_displayName` is used by `/profile`.

### Add a new setting

1. Add a property with a default to `Models/LauncherConfig.cs` and normalize it in `ConfigService.Sanitize`.
2. Add a property in `MainWindowViewModel`, load it in the constructor and include it in `BuildConfig()`.
3. Bind a control to it in `Views/MainWindow.xaml`.
4. Consume it in the relevant service through the `LauncherConfig` passed to `Launch`.

### Add a new UI view

1. Create `ViewModels/SettingsViewModel.cs` deriving from `ViewModelBase`.
2. Create `Views/SettingsView.xaml` as a `UserControl` and bind to that view model.
3. Map them in `App.xaml` resources:

   ```xml
   <DataTemplate DataType="{x:Type vm:SettingsViewModel}">
       <views:SettingsView/>
   </DataTemplate>
   ```

   (add `xmlns:vm="clr-namespace:GameLauncher.ViewModels"` and `xmlns:views="clr-namespace:GameLauncher.Views"`)
4. Expose the view model as a property on `MainWindowViewModel` (for example `CurrentPage`) and show it with
   `<ContentControl Content="{Binding CurrentPage}"/>` in `MainWindow.xaml`.
5. For file or folder dialogs, inject a delegate or small interface from the view layer, as the main view model does,
   so view models stay free of UI types.

### Add a new service

Define `IFooService` and `FooService` in `Services/`, construct it in `App.OnStartup`, pass it into the view model
constructor, and dispose it in `App.OnExit` if it owns unmanaged resources or background work.

## Limitations

- The game must be a normal Win32 `.exe`; launching through shell verbs or file associations is not supported.
- One game process at a time.
- Console output from the game appears only if the game writes to stdout/stderr (for UE4, add `-stdout` or `-log`).

## License

Add a license file of your choice before publishing (MIT or Apache-2.0 are common for tooling like this).
