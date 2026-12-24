# Switchyard

A desktop app for running coding agents side by side, using the subscriptions you already have. C#, .NET 10 and Avalonia; macOS, Windows and Linux.

```bash
dotnet run --project src/Switchyard.App
```

Needs the .NET 10 SDK or later, `git`, and [`gh`](https://cli.github.com) for pull requests.

## Providers

Switchyard starts each vendor's own command-line tool and talks to it over stdio. Sign-in happens in that tool; Switchyard never handles a password or token. API keys and cloud accounts (such as Bedrock) set in your shell are hidden from the agents by default, so usage goes to your plan.

| Provider | Command | Protocol | Tested against |
| --- | --- | --- | --- |
| Claude | `claude` | streaming JSON | the real CLI (2.1.358) |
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

## Tests

```bash
dotnet run --project tests/Switchyard.Tests
dotnet run --project tests/Switchyard.WindowTests
```

Set `SWITCHYARD_LIVE_CLAUDE` to a signed-in `claude` executable to include the live tests, which use a little of your plan.

Data is kept in the user's application data folder under `Switchyard`; set `SWITCHYARD_HOME` to move it.
