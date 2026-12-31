# Switchyard

A desktop app for running coding agents side by side, using the subscriptions you already have. C#, .NET 10 and Avalonia; macOS, Windows and Linux.

## Install

Download the latest version from the [releases page](https://github.com/asofianidis/Switchyard/releases/latest):

| System | File |
| --- | --- |
| macOS | `.dmg`, for Apple silicon (`osx-arm64`) or Intel (`osx-x64`) |
| Windows | `-setup.exe`, or a `.zip` that needs no installation |
| Linux | `.deb` or `.tar.gz`, for x64 or arm64 |

The macOS files are signed and notarised by Apple. The Windows ones are not signed, so Windows warns the first time: choose More info, then Run anyway.

You also need:

- At least one of the [agents below](#agents), signed in with your account.
- `git`, for changes, worktrees and pull requests.
- [`gh`](https://cli.github.com), signed in, for pull requests and issues.
- For the web preview, the WebView2 Runtime on Windows, or WebKitGTK on Linux (`libwebkit2gtk-4.1-0`). On Linux, notifications use `notify-send`.

To run it from source, with the .NET 10 SDK or later:

```bash
dotnet run --project src/Switchyard.App
```

## What it does

### Threads

- **Side by side.** Up to four conversations next to each other, each with its own agent, model and permission mode.
- **Sidebar.** Each thread has the icon of its project: the favicon or app icon in the repository, or two letters of the name when there is none. A thread shows the shells and subagents that it has running, also after the agent has ended its turn, and lists them above the message box. Pin, rename, archive, filter and search threads, by project. The search covers titles, messages, and the commands, output and changes of tools. Or turn it into an inbox (Settings, General) that groups them into waiting for you, working and settled. A thread settles when you say so, or when its pull request is merged.
- **Without a project.** Ask an agent something that belongs to no project, with the plus next to “No project”. Each of these threads works in a folder of its own, under `scratch` in the application data folder. The folder stays when you delete the thread, unless it is empty or you choose to delete it too.
- **One task, several agents.** Send the same message to two to four models, each in its own worktree. Compare their diffs, checks and cost side by side, then keep the one you like. This needs a project that uses git.
- **Change the agent or model in mid-conversation.** The next message goes to your new choice, and a notice in the thread says who took over. Another agent gets the messages so far, without the output of tools.
- **Continue and fork.** Go on with a conversation that began in the agent's own command line, or change an earlier message and go on from there in a new thread.
- **Queue and steer.** Messages sent while an agent works wait for their turn. “Send now” hands one over at once; an agent that cannot listen while it works is stopped first.
- **Export.** Save a conversation as Markdown. Command output is left out.

### Working with agents

- **Models and effort.** One searchable list has the models of every agent, with the effort levels that each model offers.
- **Several accounts of one agent.** Claude or Codex set up more than once, such as for two Amazon Bedrock accounts, each get a tab of their own in the model picker.
- **Agents that call each other.** Tell one agent to give work to another by name, such as “ask Codex to review this”. It can pick the model, run several at once and send them more. Each works in a thread of its own below the first, where you can follow it and answer what it asks. It gets at most the permissions of the agent that called it, and cannot call others itself. Turn this off in Settings, General.
- **Permissions.** Choose per thread what an agent may do without asking, and allow single requests once or for longer, as far as the agent offers it. See [permission modes](#permission-modes).
- **Plans and questions.** Approve a plan or keep planning, and answer the agent's questions and forms from MCP servers. You can add a note when you allow or deny something.
- **Messages.** Attach images and files, mention files with `@`, and use the agent's own slash commands. Keep messages you send often as saved prompts, and find them with the bookmark in the message box or by typing a slash and the name.
- **Answers.** Files named in an answer open in your editor. Images on your computer and those that tools return, such as screenshots, are shown. Images on the web stay links.
- **Agent setup.** See which MCP servers Claude and Codex are connected to, and open the instruction files such as `AGENTS.md` and `CLAUDE.md`.
- **Usage.** See your plan's limits and how full the context is, and turns, tokens and estimated cost by agent, project and day, as far as the agents report them.

### Git and GitHub

- **Review.** See uncommitted work, any commit, the whole branch, or what one turn changed, and take a turn back. Select lines to comment on them for the agent, or to commit only those.
- **Commit and sync.** Commit, amend, push, pull and stash, switch or create branches, and copy a worktree's changes into the project folder.
- **Written for you.** An agent can write the commit message, and commit and push in one step. It can also move uncommitted changes to a new `feature/`, `fix/` or `chore/` branch that it names after them, and write the title and description of a pull request. To have one model write all of these, the thread titles and the branch names of new worktrees, choose it in the settings, under General.
- **Pull requests.** Open, check, review and merge them, now or once checks and reviews pass. Choose the reviewers, assignees and labels of a new one. Comment on single lines, answer and resolve review threads, and run failed checks again. Ask the agent to fix checks, address a review or resolve merge conflicts.
- **All pull requests.** One page, opened from the bottom of the sidebar, lists the open pull requests of every project: yours, those that wait for your review, and the others. Open them on GitHub, or start a thread on one. If a worktree already has its branch, that opens the thread there, or starts one in it, and gets the latest commits unless there is unfinished work.
- **All worktrees.** One page, opened from the bottom of the sidebar, lists the worktrees of a project: their branches, changes and threads. See [worktrees](#worktrees).
- **Start from GitHub.** Begin a thread on an open pull request or an issue.

### Around the conversation

- **Terminal.** Your own shells in the thread's folder, in tabs. Programs in them can use the mouse, and input methods work.
- **Files.** Browse the files of the thread's folder in the side panel, and edit them there. The open file follows what an agent writes to it. If you both changed it, Switchyard asks before it saves yours over the agent's. Files that git ignores are not listed.
- **Preview.** Your web app next to the conversation, in the system's web view. Servers that a terminal or the agent mentions are offered.
- **Scheduled tasks.** Start a thread with the same message every day, on weekdays or once a week, with the agent, model and permissions you pick. This works while Switchyard is open, and it can stay in the menu bar or system tray when you close the window.
- **Awake while agents work.** The computer does not go to sleep by itself until every agent is done or waits for you. Closing the lid still puts it to sleep. Turn this off in Settings, General.
- **Notifications.** Hear when a thread is done or needs you while you are in another app, and click to open it. On Windows, a click works when Switchyard was installed with the installer.
- **Editor.** Open files and folders in VS Code, Cursor, Windsurf, Zed, Sublime Text, Rider, IntelliJ IDEA, or with a command of your own.
- **Appearance.** Light, dark or like the system, at the size you like.

## Agents

Switchyard finds the agents on your computer by itself. It starts each vendor's own command-line tool and talks to it over stdio. Sign-in happens in that tool; Switchyard never handles a password or token. API keys and cloud accounts (such as Bedrock) set in your shell are hidden from the agents by default, so usage goes to your plan. You can change that for each agent in the settings.

| Agent | Command | Protocol | Tested against |
| --- | --- | --- | --- |
| Claude | `claude` | streaming JSON | the real CLI (2.1.355) |
| Codex | `codex app-server` | app-server JSON-RPC | the real CLI and a fake agent |
| Antigravity | `agy acp` | ACP | protocol only, through a fake agent |
| Grok Build | `grok agent stdio` | ACP | the real CLI, by hand |
| Any other | your command | ACP | protocol only, through a fake agent |

To add another agent that speaks the [Agent Client Protocol](https://agentclientprotocol.com), enter its command in the settings, under Agents, such as `opencode acp`.

### Several instances of one agent

Switchyard looks for further setups of Claude and Codex, and offers each as an agent of its own, with its own models, threads and usage:

- **Aliases and functions** in zsh or bash that start the tool with another account, such as `alias ergo='CLAUDE_CODE_USE_BEDROCK=1 AWS_PROFILE=ergo claude'`. A function has to pass its arguments on with `"$@"`.
- **Scripts** on your PATH that do the same (`.cmd` or `.bat` files with `%*` on Windows).
- **Settings folders** next to the usual one, such as `~/.claude-work` or `~/.codex-work`, once the tool has used them.

A command counts when it sets something like `CLAUDE_CONFIG_DIR`, `CLAUDE_CODE_USE_BEDROCK`, `AWS_PROFILE` or `CODEX_HOME`. Commands that only add other options do not. Rename or turn off what was found in the settings, under Agents. If one is missing, add it there by its command or folder. Switchyard saves the command's name but not what an alias, function or script says, because that can hold a key. A whole command line that you type there yourself is saved as it is.

### Permission modes

| Mode | What the agent does |
| --- | --- |
| Ask first | Asks before edits and commands |
| Auto-edit | Edits files freely, asks before riskier commands |
| Auto | Its own reviewer approves what looks safe. Claude and Codex only |
| Plan | Reads and plans, changes nothing |
| Full access | Never asks. Use it only in folders you can restore |

A new thread starts with the mode you chose last, except Full access. To always start with the same one, choose it in Settings, General.

Each agent applies these with its own controls, so the details differ. Claude asks first where its model or settings do not allow Auto.

## Worktrees

A thread can work in a worktree of its own, on a new branch from the commit or branch you pick. A model names the branch and its folder after your first message, such as `switchyard/fix-sidebar-flicker-1a2b3`. Git leaves ignored files such as `.env` out of a new worktree; to copy them along, name them in a `.worktreeinclude` file at the top of the repository, in `.gitignore` syntax.

If new worktrees need preparing, give the project a command such as `npm install` in the settings, under Projects. It runs before the agent starts, but not for pull requests, whose code may not be yours.

Git checks a branch out in one folder at a time. When you switch to a branch that a worktree already has, Switchyard offers to open the thread that works there, also an archived one, or to start a new thread in it.

To see every worktree of a project, choose Worktrees at the bottom of the sidebar, or in the menu of the project. The list comes from git, so it also has those you made yourself. Each shows its branch, its uncommitted changes and the threads that work in it. You can start another thread there, open the folder, or remove the worktree. Threads that work in it stay readable but cannot go on, unless you choose to delete them too. One with uncommitted changes, or with commits that are on no branch, is never removed.

**Clean up** on that page removes, after asking, every worktree of the project where no thread is working or waiting for you: those whose threads are all settled or archived, and those without a thread. The threads stay readable, and worktrees with uncommitted changes stay.

Worktrees that deleted threads and removed projects left behind are also listed in the settings, under Projects.

## Shortcuts

With Command on macOS, and Ctrl on Windows and Linux:

| Key | Action |
| --- | --- |
| `N` | New thread |
| `D` | New thread beside this one |
| `1` to `4` | Go to a thread shown side by side |
| `W` | Close a thread shown side by side |
| `K` | Search all threads |
| `F` | Find in this thread |
| `L` | Choose a model |
| `.` | Stop the agent |
| `J` | Show or hide the side panel |
| `S` | Save the file in the side panel |
| `E` | Open in editor |
| `,` | Settings |
| `+`, `-`, `0` | Text size |

Ctrl+`` ` `` shows or hides the terminal on every system.

## Data and network

Switchyard itself only contacts GitHub: once a day, to ask for the latest version, which you can turn off in the settings, to download that version when you ask for it, and through `gh` for pull requests. The agents talk to their own providers. When one calls another, the task it writes goes to the provider of the other.

Data is kept in the user's application data folder under `Switchyard`; set `SWITCHYARD_HOME` to move it. Conversations are plain JSON files there, one for each thread. Errors are logged on your computer only; you can open the log folder from the settings, under About.

## Contributing

Issues and pull requests are welcome.

### Layout

- `src/Switchyard.Core`: no UI. `Providers/` has one driver per protocol, all emitting the same `AgentEvent`s. `Threads/ThreadController` owns one thread's transcript, session and queue. `Orchestration/` is the MCP server through which agents call each other. An agent starts it as `Switchyard --agent-tools`, which only passes messages on to the running app. `Git/` wraps `git` and `gh`.
- `src/Switchyard.App`: the Avalonia interface.
- `tests/Switchyard.Tests`: drives real child processes through `Switchyard.FakeAgent`.
- `tests/Switchyard.WindowTests`: clicks and types in the real window without a display. Name a folder in `SWITCHYARD_SHOTS` to save pictures.
- `tests/Switchyard.UiCheck`: drives the real window headlessly and saves screenshots. It needs a signed-in Claude Code, and takes an output folder and a project folder.

To add a provider that speaks ACP, add its launch line to `ProviderCatalog`. Set `ListsModels` if it can tell its models before a conversation starts; otherwise they show after the first message. For another protocol, implement `IAgentDriver`.

### Tests

```bash
dotnet run --project tests/Switchyard.Tests
dotnet run --project tests/Switchyard.WindowTests
```

Set `SWITCHYARD_LIVE_CLAUDE` to a signed-in `claude` executable to include the live tests, which use a little of your plan. `SWITCHYARD_LIVE_CODEX`, `SWITCHYARD_LIVE_ANTIGRAVITY` and `SWITCHYARD_LIVE_GROK` do the same for the other agents.

Pull requests are built and tested on Windows and Ubuntu, but not on macOS. If you have a Mac, run the tests there too.

## License

[MIT](LICENSE)
