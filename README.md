![Arcanum banner](docs/media/arcanum-banner.png)

# Arcanum

Local Windows chat with a WPF desktop, SQLite history, and llama.cpp GGUF inference. Turn 1 uses a single loaded model and a single active reply.

## Setup Once Update within the App

**You only need the main Windows ZIP to install Arcanum.** The Stable Diffusion pack is optional, and Arcanum downloads the app-only update ZIP itself when an update is available.

1. Download [Arcanum-1.0.1-win-x64.zip](https://github.com/frainkey1/Arcanum/releases/download/v1.0.1/Arcanum-1.0.1-win-x64.zip) for Windows x64.
2. Right-click the ZIP, choose **Extract All…**, and pick a folder you can write to. Open `Arcanum.exe` from the extracted folder. Keep the `app`, `runtime`, and `licenses` folders beside it.
3. In Arcanum, go to **Settings → Model Library**. Use **Explore Models** to download a compatible chat model, or choose **Link GGUF…** on the **Library** tab to add one you already have. Then select your model in Arc Chat.

**Optional image generation.** Close Arcanum and download the [Stable Diffusion 1.5 pack](https://github.com/frainkey1/Arcanum/releases/download/v1.0.0/Arcanum-Stable-Diffusion-1.5-Q4_0.zip). Choose **Extract All…** and set the destination to the folder that already contains `Arcanum.exe`. The pack adds files to the existing `runtime` and `licenses` folders. Reopen Arcanum and choose **Media and files → Generate images or video**. The pack includes the model license and usage terms.

For future releases, go to **Settings → Support → Check for updates**. When a newer version is available, choose **Download and install**. Arcanum verifies the update, replaces the app files, and restarts. Your chats, settings, and models stay in place. You can also turn on **Automatically check for updates**.

## Screenshots

| Arc Chat · Indigo | Arc Chat · Dark |
| --- | --- |
| [![Arc Chat in the indigo theme](docs/media/arc-chat-indigo.png)](docs/media/arc-chat-indigo.png) | [![Arc Chat in the dark theme](docs/media/arc-chat-dark.png)](docs/media/arc-chat-dark.png) |
| **Chat with the built-in browser** | **Model Library** |
| [![Arc Chat with its built-in browser open](docs/media/arc-chat-browser.png)](docs/media/arc-chat-browser.png) | [![Arcanum Model Library showing local GGUF models](docs/media/model-library.png)](docs/media/model-library.png) |

## Build from source

From this directory in PowerShell:

```powershell
./scripts/Prepare-Runtime.ps1 -IncludeReferenceModel
./scripts/Prepare-BrowserExtensions.ps1
./scripts/Build.ps1 -Configuration Release
./scripts/Verify-Turn1.ps1 -Configuration Release
./scripts/Publish.ps1
```

Publish prints the path to the self-contained Windows x64 desktop executable. Open the model picker beside **Send**. Choose **Add GGUF…** for the first model, such as the reference model under `artifacts/turn1/assets`. To switch models later, filter the list and select a model. Selection starts the worker automatically.

To package an update, pass `-Version X.Y.Z` to `Publish.ps1` and attach the generated `Arcanum-win-x64-app.zip` to the matching GitHub release tag `vX.Y.Z`.

Choose CPU or Vulkan under **Settings → Runtime → GGUF backend**. The selection is saved and applied to the current model when chat is idle.

Open **Settings → Chat** to set **Reply style** and preview emojis at the size used in chat. **Off** uses the model's default behavior. **Occasional** and **Expressive** encourage one or two emojis when they fit the reply. **Gesture skin tone** guides the model when it chooses a gesture with a skin-tone variant. Replies stay Unicode for saved chats and copying. The artwork is bundled for offline use.

During an active operation, press Esc or submit an interruption phrase such as “Hold that thought,” “Never mind,” “Thanks, that's enough,” or “New topic.” The app preserves the chat and any partial reply, then waits for the next message. Explicit commands such as `/stop`, `/pause`, and `/hold` are handled locally. Retry appears in the conversation when recovery is available.

When a model finishes without producing text, **Retry** appears in that reply’s place. It uses the original prompt and streams the next attempt into the same spot. Older empty attempts disappear when that prompt already has a later reply.

Use **Show tabs** at the right of the chat header or press **Ctrl+T** to open the workspace. Enter a web address, choose a text or image file, or choose a folder to search. **Context → View all** opens the current branch's context in its own tab. Hiding the workspace preserves open tabs, and **Full view** expands the active tab above the composer.

Web tabs use the installed Microsoft Edge WebView2 Runtime and store browser data in the app's data folder. Select text on a page and choose **Ask Arcanum** from the toolbar or the right-click menu to add the excerpt, title, and URL to the editable draft. Type your question and send it from the composer. Local chat and file previews work offline. [WebView2 for WPF](https://learn.microsoft.com/en-us/microsoft-edge/webview2/get-started/wpf)

Both **New tab** and loaded pages have a browser toolbar. Use **Browser options** to open website History and Bookmarks or show and hide the composer for the current tab. The star beside the address bar saves the current page. On a loaded page, the menu also offers Find, Print, Zoom, screenshots, and a volume boost for a supported media player.

Address suggestions put browsing history first, followed by built-in website matches and optional DuckDuckGo search predictions. Double-click the address in a loaded tab to select the full URL. Right-click selected text to copy it as plain text, read it aloud with Windows voices, or translate it with a configured local model. If Internet Download Manager is installed, right-click an HTTP(S) link to send it to IDM.

Open **Settings → Browser** to install from the Chrome Web Store, load a compatible unpacked Manifest V3 extension, or manage the bundled DuckDuckGo Search & Tracker Protection and uBlock Origin Lite packages. On a Chrome Web Store listing, choose **Browser options → Install from Chrome Web Store…** to review permissions and install the signed package. Arcanum checks enabled store imports for updates and asks for approval when requested access expands. **Check for extension updates** runs a manual check.

The **Extensions** puzzle piece lists installed extensions and lets you pin shortcuts beside the address bar. A pinned shortcut opens the extension's dedicated options page when available, or its Browser settings controls. Extensions share Arcanum's browser profile. Reload open pages after changing an extension. Chrome-style extension popups are unavailable in WebView2.

The publisher includes pinned, checksum-verified Chromium packages from [DuckDuckGo](https://github.com/duckduckgo/duckduckgo-privacy-extension/releases/tag/2026.12.4) and [uBlock Origin Lite](https://github.com/uBlockOrigin/uBOL-home/releases/tag/2026.1204.2038). Installation from Settings uses those local packages.

Set `ARCANUM_VERIFY_EXTENSION_NETWORK=1` before running `Verify-Turn1.ps1` to also check request blocking against the public privacy test page from an isolated browser profile.

## Team Workspace

Open **Show tabs → Team Workspace**, then create a team project or choose an existing project. Add team members with **Add member**, choose a registered GGUF for each member, and select a supervisor. Use **Send** to ask the supervisor to coordinate or choose a specific recipient. Alongside the conversation, the workspace keeps tasks, files, decisions, and check results. **Stop run** pauses the current task. Use **Resume tasks** to continue queued or paused work.

Each project begins in a dedicated team folder. In **Project folder and permissions**, select **Open local folder** to work with an existing local folder, or use **Create Git worktree** to work from a separate checkout of a repository's committed HEAD. Enable file edits for that folder and each applicable role. Approve an executable and its arguments to let designated roles run a build or test command. Approved executables run with your Windows account permissions.

To remove a project, select it in the projects menu and choose **Delete project**, or use **Delete project** under **Project folder and permissions**. The confirmation lists project-created folders that go to the Recycle Bin. Existing attached folders are kept, and project chats move to **All chats**.

The team uses Arcanum's existing GGUF worker one role at a time. The size of the roster and the model assigned to each role are configurable. Save individual roles for reuse or copy a roster from another project.

## Plugins, skills and project tools

Use the rail buttons to open **Plugins** and **Skills**. Skills are local `SKILL.md` folders with optional bundled files. Create or import a skill, enable it, and choose it from the composer’s **Media and files** menu or set a project default. The app records the version used for a chat reply. Choose **Project model** to override the app’s default GGUF for that project.

In **Plugins**, install the bundled **Text Tools** plugin to count words, lines, and characters, or choose **Install from file** to import a local MCP bundle. In **Settings → Permissions**, turn on **Local plugins** to use installed tools. The Plugins page imports compatible native `.mcpb` bundles or standalone Windows executables, retains the previous revision for rollback, and can inspect a server in an AppContainer. Select **Project plugin access** in Project tools for each project that should use a plugin. A call is reviewed separately and bound to its plugin revision and arguments.

Open **Project tools** from the projects menu or the composer. Queue reads, searches, Git reviews, edits, commands, and plugin calls. `/tool <request>` lets a local GGUF suggest a proposal for review. Review the exact action, then allow it once, grant it for the project, or deny it. A Team Workspace task pauses at a proposed file change or command and can resume after review. Completed and interrupted operations remain in the project tool list.

**Project schedules** can register Arcanum’s per-user Windows runner for reminders and recurring digests of imported sources. Use its history to review completed, blocked, and missed occurrences. The runner can work when Arcanum’s window is closed. Revoke access in Permissions or pause the schedule from its project.

## Local media

Open **Media and files** beside the chat composer. **Voice** records or transcribes audio, lets you edit the timestamped transcript, and can read a local chat reply using an installed Windows voice. **Vision** previews images, captured windows, and video frames before analyzing them. **Generate** previews and exports the result of local image, edit, or clip jobs.

For an image reply, type a direct request such as “Make me an image of a lighthouse at dawn” or use `/image` followed by a description. Choose the Z-Image-Turbo pack under **Settings → Model Library → Arc Chat, Arc Code, or Arc Work → Image**. Each workspace has its own pack selection. The **Generate** tab retains its separate Stable Diffusion and Wan settings. For a development or release build, stage the Vulkan worker with `scripts/Prepare-DiffusionPack.ps1` and the three Z-Image-Turbo weights with `scripts/Prepare-ChatImagePack.ps1` before publishing.

Use **Settings → Devices** for the microphone, playback voice and output, transcription language, and camera defaults. Video sampling and camera capture use a local FFmpeg and FFprobe pair. The prepared English speech and SmolVLM vision packs are included by Publish when installed under `runtime`. Prepare them explicitly with `scripts/Prepare-SpeechPack.ps1` and `scripts/Prepare-VisionPack.ps1`. For compatible image and video weights and setup, see [Local generation](docs/local-generation.md).

Arcanum stores chat data, preferences, skills, and workspace files in `%USERPROFILE%\.arcanum`. The default download folder is `%USERPROFILE%\.arcanum\models`. On first launch, Arcanum copies the previous LocalChat profile if `.arcanum` does not already exist. Existing model files stay where they are and remain available from the Library. To keep smoke testing separate, start the executable with `--data-dir <path>`. Development builds also accept `--runtime-dir <path>`.

The native isolation probe needs a Windows process context that can create a per-user AppContainer profile. `Verify-Turn1.ps1 -SkipIsolation` runs the conversation, desktop, hardware, and force-close checks independently. Tool execution is unavailable in the desktop at this stage.
