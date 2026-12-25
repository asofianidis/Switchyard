# Switchyard

A desktop app for running coding agents side by side, using the subscriptions you already have. C#, .NET 10 and Avalonia; macOS, Windows and Linux.

## Install

Downloads are on the [releases page](https://github.com/asofianidis/Switchyard/releases) once a version is published. The macOS ones are signed and notarised by Apple. The Windows ones are not signed yet, so Windows warns the first time: choose More info, then Run anyway. For Linux there are packages for x64 and arm64.

To run it from source, with the .NET 10 SDK or later:

```bash
dotnet run --project src/Switchyard.App
```

It needs `git`, [`gh`](https://cli.github.com) for pull requests, and at least one of the agents below.

## What it does

- **Threads side by side.** Up to four conversations next to each other, each with its own agent, model and permission mode. Pin, filter and search them in the sidebar, or turn it into an inbox (Settings, General) that groups them into waiting for you, working and settled.
- **Threads without a project.** Ask an agent something that belongs to no project, with the plus next to “No project” in the sidebar. Each of these threads works in a folder of its own, under `scratch` in the application data folder. It stays when you delete the thread, unless it is empty or you choose to delete it too.
- **One task, several agents.** Send the same message to several, each in its own worktree. Compare their diffs, checks and cost side by side, then keep the one you like.
- **Change the agent or model in mid-conversation.** Pick another at any time, and the next message goes to it. A notice in the thread says who took over. Another agent gets the messages so far, without the output of tools.
- **Several accounts of one agent.** Claude or Codex set up more than once, such as for two Amazon Bedrock accounts, each get a tab of their own in the model picker.
- **Pick up where you left off.** Continue a conversation that began in the agent's own command line, and send a message to an agent while it works.
- **Review.** See uncommitted work, any commit, or what one turn changed, and take a turn back. Select lines to comment on them for the agent, or to commit only those. The agent can write the commit message, and commit and push in one step. It can also write the title and description of a pull request. To have one model write all of these and the thread titles, choose it in the settings, under General.
- **Pull requests.** Open, check, review and merge them, comment on single lines, answer and resolve review threads, run failed checks again, let the agent resolve merge conflicts, or start a thread on a pull request or an issue.
- **Terminal.** Your own shells in the thread's folder, with Ctrl+`. Programs in them can use the mouse, and input methods work.
- **Preview.** Your web app next to the conversation. Uses the system's web view: WebView2 on Windows, and WebKitGTK on Linux.
- **Scheduled tasks.** Start a thread with the same message every day or week, with the agent and model you pick, while Switchyard is open. It can stay in the menu bar or system tray.
- **Saved prompts.** Keep messages you send often, and find them with the bookmark in the message box or by typing a slash and the name.
- **Usage.** See turns, tokens and estimated cost by agent, project and day, as far as the agents report them.
- **Notifications.** Hear when a thread is done or needs you while you are elsewhere, and click to open it. On Windows, a click works when Switchyard was installed with the installer.
- **Agent setup.** See which MCP servers are connected, open the instruction files, and let an agent always do something in a project.
- **The agents' own features.** Slash commands, plans, questions, forms from MCP servers, attached images and files, and usage limits. Files named in an answer open in your editor, and images on your computer are shown. Images on the web stay links.
- **Export.** Save a conversation as Markdown. Command output is left out.

## Providers

Switchyard starts each vendor's own command-line tool and talks to it over stdio. Sign-in happens in that tool; Switchyard never handles a password or token. API keys and cloud accounts (such as Bedrock) set in your shell are hidden from the agents by default, so usage goes to your plan.

| Provider | Command | Protocol | Tested against |
| --- | --- | --- | --- |
| Claude | `claude` | streaming JSON | the real CLI (2.1.355) |
| Codex | `codex app-server` | app-server JSON-RPC | the real CLI and a fake agent |
| Antigravity | `agy acp` | ACP | protocol only, through a fake agent |
| Grok Build | `grok agent stdio` | ACP | the real CLI, by hand |
| Any other | your command | ACP | protocol only, through a fake agent |

### Several instances of one agent

Switchyard looks for further setups of Claude and Codex, and offers each as an agent of its own, with its own models, threads and usage:

- **Aliases and functions** in zsh or bash that start the tool with another account, such as `alias ergo='CLAUDE_CODE_USE_BEDROCK=1 AWS_PROFILE=ergo claude'`. A function has to pass its arguments on with `"$@"`.
- **Scripts** on your PATH that do the same (`.cmd` or `.bat` files with `%*` on Windows).
- **Settings folders** next to the usual one, such as `~/.claude-work` or `~/.codex-work`, once the tool has used them.

A command counts when it sets something like `CLAUDE_CONFIG_DIR`, `CLAUDE_CODE_USE_BEDROCK`, `AWS_PROFILE` or `CODEX_HOME`. Commands that only add other options do not. Rename or turn off what was found in the settings, under Agents. If one is missing, add it there by its command or folder. Switchyard saves the command's name but not what an alias, function or script says, because that can hold a key. A whole command line that you type there yourself is saved as it is.

## Layout

- `src/Switchyard.Core`: no UI. `Providers/` has one driver per protocol, all emitting the same `AgentEvent`s. `Threads/ThreadController` owns one thread's transcript, session and queue. `Git/` wraps `git` and `gh`.
- `src/Switchyard.App`: the Avalonia interface.
- `tests/Switchyard.Tests`: drives real child processes through `Switchyard.FakeAgent`.
- `tests/Switchyard.WindowTests`: clicks and types in the real window without a display. Name a folder in `SWITCHYARD_SHOTS` to save pictures.
- `tests/Switchyard.UiCheck`: drives the real window headlessly and saves screenshots.

To add a provider that speaks ACP, add its launch line to `ProviderCatalog`. Set `ListsModels` if it can tell its models before a conversation starts; otherwise they show after the first message. For another protocol, implement `IAgentDriver`.

## Worktrees

A thread can work in a worktree of its own, on a new branch from the commit or branch you pick. Git leaves ignored files such as `.env` out of a new worktree; to copy them along, name them in a `.worktreeinclude` file at the top of the repository, in `.gitignore` syntax.

If new worktrees need preparing, give the project a command such as `npm install` in the settings. It runs before the agent starts, but not for pull requests, whose code may not be yours.

## Tests

```bash
dotnet run --project tests/Switchyard.Tests
dotnet run --project tests/Switchyard.WindowTests
```

Set `SWITCHYARD_LIVE_CLAUDE` to a signed-in `claude` executable to include the live tests, which use a little of your plan. `SWITCHYARD_LIVE_CODEX`, `SWITCHYARD_LIVE_ANTIGRAVITY` and `SWITCHYARD_LIVE_GROK` do the same for the other agents. So far that of Codex has been run.

## Releases

`packaging/package.sh osx-arm64` (or `osx-x64`, `win-x64`, `linux-x64`, `linux-arm64`) builds the downloads for one system into `artifacts/`, on that system.

To publish a release for everyone, open the [Release workflow](https://github.com/asofianidis/Switchyard/actions/workflows/release.yml), choose Run workflow on `main`, and pick what goes up: the patch, minor or major number. The version follows from the latest `v` tag, so there is nothing to edit; to skip ahead, enter an exact one such as `0.2.0`. A draft has no tag, and so does not count until it is published. The workflow builds all the downloads, and only when every one succeeded makes the tag and the release. It can also prepare a draft, or only build the packages. Nothing else starts it: not pull requests, and not tags.

To sign for macOS, set `SIGN_IDENTITY` to a Developer ID certificate in your keychain. To notarise as well, set `NOTARY_PROFILE` to a profile saved with `xcrun notarytool store-credentials`.

To sign for Windows, set `SIGN_COMMAND` to a program or `.cmd` file that signs the file it is given, for example with `signtool`. No release does this yet, because it needs a certificate from a paid service.

On GitHub, the workflow does both of the macOS steps, using these repository secrets:

- `MACOS_CERTIFICATE`: the Developer ID Application certificate and its key, as a base64 `.p12`
- `MACOS_CERTIFICATE_PASSWORD`: the password of that `.p12`
- `APPLE_ID`: the email address of the Apple developer account
- `APPLE_APP_PASSWORD`: an app-specific password for that account

## Data and network

Switchyard itself only contacts GitHub: once a day, to ask for the latest version, which you can turn off in the settings, to download that version when you ask for it, and through `gh` for pull requests. The agents talk to their own providers.

Data is kept in the user's application data folder under `Switchyard`; set `SWITCHYARD_HOME` to move it.
