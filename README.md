# PlayFab Learn — Unity Multiplayer POC

A Unity-based proof-of-concept demonstrating PlayFab Auth, Lobby, Matchmaking, Party (real-time chat + game data), Player Statistics, and Leaderboards through three mini-games (Tag, Pong, Reversi).

See [`PlayFab Copilot Plugin - POC.md`](./PlayFab%20Copilot%20Plugin%20-%20POC.md) for the full feature inventory, architecture diagrams, and iteration log.

## Requirements

- **Unity** 2022.3 LTS or newer (the version this project was built with — open with the same or compatible version).
- **Windows** target (this POC has only been validated on Windows; the macOS / iOS Party SDK native binaries are intentionally excluded from the repo to keep it lean — re-import the PlayFab Party SDK package if you need to build for an Apple platform).
- A **PlayFab title** with the following enabled in Game Manager:
  - **Title Settings → API Features → Allow client to post player statistics** = ON.
  - A **Statistic** named `highScore` with **Aggregation = Maximum**.
  - **Multiplayer → Matchmaking** queue named `default2p` (or update `MatchmakingService.QueueName`) with `MinPlayers = MaxPlayers = 2`.
  - **Party** enabled for the title.

## Setup

1. Clone the repo:
   ```
   git clone <repo-url>
   cd PlayFabLearn
   ```
2. Open the folder in Unity Hub → "Open" → select this directory.
3. **Set your PlayFab Title ID.** This repo ships with the Title ID blanked out — every cloner must point the project at their own PlayFab title before running:
   - In Unity, open `Assets/PlayFabSDK/Shared/Public/Resources/PlayFabSharedSettings.asset` (Project view → search for `PlayFabSharedSettings`).
   - In the Inspector, paste your Title ID into the **Title Id** field.
   - Save the project (`Ctrl+S`).
   - Alternatively, edit the file directly with a text editor and set the `TitleId:` line, e.g. `TitleId: ABCDE`.
   - ⚠️ Do **not** fill in `DeveloperSecretKey` — it must stay blank in any client build (it's a server-only secret).
4. Open the scene under `Assets/Scenes/` and press **Play**.

## Running a multiplayer test on one machine

- Build a Standalone player (`File → Build Settings → Build`) and launch the executable.
- Run the Unity Editor in Play mode in parallel — both will log in as separate anonymous accounts and can matchmake against each other.

## Project layout

- `Assets/Scripts/Auth/` — anonymous login, entity token.
- `Assets/Scripts/Lobby/` — Lobby create/join/leave/search.
- `Assets/Scripts/Matchmaking/` — ticket flow + per-match host election.
- `Assets/Scripts/Party/` — Party SDK init, network, chat, game-data channel.
- `Assets/Scripts/Leaderboards/` — stat read/write + multi-shot refresh.
- `Assets/Scripts/Games/` — `MiniGameBase`, `GameManager`, Tag, Pong, Reversi.
- `Assets/Scripts/UI/` — `DebugUI` (menus, chat, leaderboard panel).
- `Assets/Scripts/Profile/` — display name service.
