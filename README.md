# Switchyard

A desktop app for running coding agents side by side, using the subscriptions you already have. C#, .NET 10 and Avalonia; macOS, Windows and Linux.

## Install

Downloads are on the [releases page](https://github.com/asofianidis/Switchyard/releases) once a version is published. They are not signed with a paid certificate yet, so macOS and Windows warn the first time: on macOS, allow it under System Settings, Privacy & Security; on Windows, choose More info, then Run anyway.

To run it from source, with the .NET 10 SDK or later:

```bash
dotnet run --project src/Switchyard.App
```

It needs `git`, [`gh`](https://cli.github.com) for pull requests, and at least one of the agents below.

## What it does

- **Threads side by side.** Up to four conversations next to each other, each with its own agent, model and permission mode. Pin, filter and search them in the sidebar, or turn it into an inbox (Settings, General) that groups them into waiting for you, working and settled.
- **One task, several agents.** Send the same message to several, each in its own worktree, then keep the one you like.
- **Pick up where you left off.** Continue a conversation that began in the agent's own command line, and send a message to an agent while it works.
- **Review.** See uncommitted work, any commit, or what one turn changed, and take a turn back. Select lines to comment on them for the agent, or to commit only those. The agent can write the commit message, and commit and push in one step.
- **Pull requests.** Open, check, review and merge them, comment on single lines, run failed checks again, or start a thread on a pull request or an issue.
- **Terminal.** Your own shells in the thread's folder, with Ctrl+`. Programs in them can use the mouse, and input methods work.
- **Preview.** Your web app next to the conversation. Uses the system's web view: WebView2 on Windows, and WebKitGTK on Linux.
- **Scheduled tasks.** Start a thread with the same message every day or week, while Switchyard is open. It can stay in the menu bar or system tray.
- **Agent setup.** See which MCP servers are connected, open the instruction files, and let an agent always do something in a project.
- **The agents' own features.** Slash commands, plans, questions, forms from MCP servers, attached images and files, and usage limits. Files named in an answer open in your editor.
- **Export.** Save a conversation as Markdown. Command output is left out.

## Providers

Switchyard starts each vendor's own command-line tool and talks to it over stdio. Sign-in happens in that tool; Switchyard never handles a password or token. API keys and cloud accounts (such as Bedrock) set in your shell are hidden from the agents by default, so usage goes to your plan.

| Provider | Command | Protocol | Tested against |
| --- | --- | --- | --- |
| Claude | `claude` | streaming JSON | the real CLI (2.1.355) |
| Codex | `codex app-server` | app-server JSON-RPC | a fake agent |
| Cursor | `cursor-agent acp` | ACP | protocol only, through a fake agent |
| Antigravity | `agy acp` | ACP | protocol only, through a fake agent |
| Grok Build | `grok agent stdio` | ACP | protocol only, through a fake agent |
| Any other | your command | ACP | protocol only, through a fake agent |

## Layout

- `src/Switchyard.Core`: no UI. `Providers/` has one driver per protocol, all emitting the same `AgentEvent`s. `Threads/ThreadController` owns one thread's transcript, session and queue. `Git/` wraps `git` and `gh`.
- `src/Switchyard.App`: the Avalonia interface.
- `tests/Switchyard.Tests`: drives real child processes through `Switchyard.FakeAgent`.
- `tests/Switchyard.WindowTests`: clicks and types in the real window without a display. Name a folder in `SWITCHYARD_SHOTS` to save pictures.
- `tests/Switchyard.UiCheck`: drives the real window headlessly and saves screenshots.

To add a provider that speaks ACP, add its launch line to `ProviderCatalog`. For another protocol, implement `IAgentDriver`.

## Worktrees

A thread can work in a worktree of its own, on a new branch from the commit or branch you pick. Git leaves ignored files such as `.env` out of a new worktree; to copy them along, name them in a `.worktreeinclude` file at the top of the repository, in `.gitignore` syntax.

If new worktrees need preparing, give the project a command such as `npm install` in the settings. It runs before the agent starts, but not for pull requests, whose code may not be yours.

## Tests

```bash
dotnet run --project tests/Switchyard.Tests
dotnet run --project tests/Switchyard.WindowTests
```

Set `SWITCHYARD_LIVE_CLAUDE` to a signed-in `claude` executable to include the live tests, which use a little of your plan.

## Releases

`packaging/package.sh osx-arm64` (or `osx-x64`, `win-x64`, `linux-x64`, `linux-arm64`) builds the downloads for one system into `artifacts/`, on that system. Pushing a tag such as `v0.2.0` builds them all and prepares a draft release.

To sign for macOS, set `SIGN_IDENTITY` to a Developer ID certificate in your keychain. To notarise as well, set `NOTARY_PROFILE` to a profile saved with `xcrun notarytool store-credentials`.

On GitHub, tags and manual runs do both, using these repository secrets:

- `MACOS_CERTIFICATE`: the Developer ID Application certificate and its key, as a base64 `.p12`
- `MACOS_CERTIFICATE_PASSWORD`: the password of that `.p12`
- `APPLE_ID`: the email address of the Apple developer account
- `APPLE_APP_PASSWORD`: an app-specific password for that account

## Data and network

Switchyard itself only contacts GitHub: once a day, to ask for the latest version, which you can turn off in the settings, and through `gh` for pull requests. The agents talk to their own providers.

Data is kept in the user's application data folder under `Switchyard`; set `SWITCHYARD_HOME` to move it.
