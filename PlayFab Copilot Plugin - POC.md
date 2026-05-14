# PlayFab Copilot Plugin — Proof of Concept

A Unity-based proof of concept for a PlayFab multiplayer learning plugin in GitHub Copilot CLI. Built incrementally across many short iterations, driven by a zero-knowledge user being tutored on PlayFab one feature at a time.

---

## Feature Summary

### 🟦 PlayFab / Backend Features

| Feature | Implementation | File(s) |
|---|---|---|
| **Anonymous login** | `LoginWithCustomID` with auto-generated/persisted device ID | `AuthService.cs` |
| **Entity token** | Captured from login result, used for Lobby/Party auth | `AuthService.cs` |
| **Display name** | `UpdateUserTitleDisplayName`, persisted, fallback suffix from EntityId | `DisplayNameService.cs` |
| **Lobby — Create / Join / Leave** | PlayFab Lobby API; private + matchmaking-linked lobbies | `LobbyService.cs` |
| **Lobby — Membership tracking** | `OnLobbyChanged` event, member dump, owner detection | `LobbyService.cs` |
| **Lobby — Auto-cleanup** | `LeaveLobby` on `OnApplicationQuit` / `OnDestroy` | `LobbyService.cs` |
| **Lobby — Search by match** | `FindLobbies` with `SearchData["matchId"]` filter | `LobbyService.cs` |
| **Matchmaking** | `CreateMatchmakingTicket`, ticket polling, `GetMatch`, deterministic per-match host election (SHA1 hash of MatchId+EntityId) | `MatchmakingService.cs` |
| **Player Statistics — Read** | `GetPlayerStatistics` on login → cache `_localTotal` | `LeaderboardService.cs` |
| **Player Statistics — Write** | `UpdatePlayerStatistics` (Max-aggregated `highScore`); delta-semantics on top of cached total | `LeaderboardService.cs` |
| **Leaderboards — Top N** | `GetLeaderboard` with multi-shot read (1s/3s/6s) for eventual consistency | `LeaderboardService.cs` |
| **Event-driven refresh** | `OnLeaderboardRefreshed`, `OnScoreSubmitted`, `OnLoginSucceeded`, `OnLobbyChanged` events drive UI without polling | `*Service.cs`, `DebugUI.cs` |

### 🟩 PlayFab Party (Real-Time Multiplayer) Features

| Feature | Implementation | File(s) |
|---|---|---|
| **PlayFab Party SDK init** | `PartyManager.SetThreadAffinityMask`, `Initialize(titleId)`, per-frame `DoWork` pump | `PartyService.cs` |
| **Party network — Create** | Owner creates `PartyNetwork`, advertises descriptor in lobby `SearchData["partyDescriptor"]` | `PartyService.cs` |
| **Party network — Auto-join** | Non-owner reads descriptor from lobby change, calls `JoinNetwork` | `PartyService.cs` |
| **Local user / endpoints** | `CreateLocalUser`, `CreateEndpoint`, ready-state tracking | `PartyService.cs` |
| **Text chat channel** | Reliable message channel, sender display-name resolution, in-UI chat panel | `PartyService.cs`, `DebugUI.cs` |
| **Game data channel** | Custom binary protocol (`IdByte` per game + opcode + payload) routed via `OnGameMessage` | `MiniGameBase.cs`, `PartyService.cs` |
| **Display-name resolution** | `EntityNames` cache populated from chat metadata + lobby members; `ResolveName(entityId)` | `PartyService.cs` |
| **Owner-as-referee pattern** | One client owns simulation, others send intents and receive authoritative state | `TagGame.cs`, `PongGame.cs`, `ReversiGame.cs` |
| **3 mini-games over Party** | • **Tag** (id 0x10): real-time positions, "it" tagging<br>• **Pong** (id 0x20): paddle sync, ball physics, score race<br>• **Reversi** (id 0x40): turn-based 8×8 Othello with move validation | `Games/*.cs` |
| **Per-game lifecycle** | `GameManager` registers factories, broadcasts game-start/stop, routes messages | `GameManager.cs` |
| **Win → leaderboard** | Each game's winner submits `+1`; all clients trigger `RefreshSoon` (multi-shot) so the panel updates everywhere without manual refresh | `*Game.cs` + `LeaderboardService.cs` |

### 🟨 Cross-cutting / Quality-of-Life

| Feature | File(s) |
|---|---|
| Mouse-only menu (Lobby / Party / Matchmaking / Games), button-driven | `DebugUI.cs` |
| 3-column leaderboard table (Rank \| Player \| Score) | `DebugUI.cs` |
| Chat panel (4/5 width) + Leaderboard panel (1/5 width), black backgrounds | `DebugUI.cs` |
| Centralized `AuthService.IsLoggedIn` / `EntityId` / `EntityType` | `AuthService.cs` |
| `PlayFabEvents` static event hub (login succeeded, etc.) | `PlayFabEvents.cs` |

---

## Architecture

### High-Level Component Diagram

```mermaid
graph TB
    subgraph Client["Unity Client"]
        UI[DebugUI<br/>menus · chat · leaderboard panel]

        subgraph Services["Service Layer (MonoBehaviours on GameManager)"]
            Auth[AuthService<br/>LoginWithCustomID · EntityId]
            Name[DisplayNameService<br/>UpdateUserTitleDisplayName]
            Lobby[LobbyService<br/>Create · Join · Leave · Search]
            MM[MatchmakingService<br/>Tickets · GetMatch · Host election]
            Party[PartyService<br/>Network · Endpoints · Chat · Game channel]
            LB[LeaderboardService<br/>Stats read/write · Top N · RefreshSoon]
        end

        subgraph Games["Game Layer"]
            GM[GameManager<br/>factories · routing by IdByte]
            MGB[MiniGameBase<br/>OnGameStart/Stop/Message]
            Tag[TagGame<br/>0x10]
            Pong[PongGame<br/>0x20]
            Rev[ReversiGame<br/>0x40]
        end

        Events[(PlayFabEvents<br/>static event hub)]
    end

    subgraph PlayFab["PlayFab Cloud"]
        PFAuth[Auth API]
        PFProfile[Profile / Title Data]
        PFLobby[Lobby Service]
        PFMM[Matchmaking Service]
        PFStats[Player Statistics<br/>+ Leaderboards]
    end

    subgraph PartyCloud["PlayFab Party Cloud"]
        PNet[Party Network<br/>relay + endpoints]
    end

    UI --> Auth & Lobby & MM & Party & LB & GM
    Auth --> PFAuth
    Auth -.fires.-> Events
    Name --> PFProfile
    Lobby --> PFLobby
    MM --> PFMM
    MM -.chains.-> Lobby
    MM -.chains.-> Party
    Lobby -.descriptor.-> Party
    Party <--> PNet
    LB --> PFStats
    Events -.OnLogin.-> LB & UI
    Lobby -.OnLobbyChanged.-> Party & UI
    LB -.OnLeaderboardRefreshed.-> UI
    GM --> MGB
    MGB --> Tag & Pong & Rev
    Tag & Pong & Rev -. Send/Receive .-> Party
    Tag & Pong & Rev -. SubmitScore .-> LB
```

### Matchmaking → Lobby → Party Sequence

```mermaid
sequenceDiagram
    participant P1 as Player 1
    participant P2 as Player 2
    participant MM as PlayFab Matchmaking
    participant L as PlayFab Lobby
    participant N as PlayFab Party Network

    P1->>MM: CreateMatchmakingTicket
    P2->>MM: CreateMatchmakingTicket
    MM-->>P1: Match found (MatchId)
    MM-->>P2: Match found (MatchId)
    Note over P1,P2: Both compute SHA1(MatchId+EntityId)<br/>→ same host elected

    P1->>L: CreateLobby (host)
    P1->>N: Create Party Network
    P1->>L: Update SearchData["partyDescriptor"]
    P2->>L: FindLobbies by MatchId
    L-->>P2: Lobby + descriptor
    P2->>L: JoinLobby
    P2->>N: JoinNetwork(descriptor)
    Note over P1,P2: Connected — chat & game channels live
```

### In-Game Message Flow (Owner-as-Referee)

```mermaid
sequenceDiagram
    participant Owner as Owner Client
    participant Net as Party Network
    participant Peer as Non-Owner Client
    participant LB as Leaderboard

    Note over Owner,Peer: GameManager.StartGame(Reversi) on both
    Owner->>Net: Hello (id 0x40, op 0x10)
    Peer->>Net: Hello
    Net->>Owner: Peer hello → seat as White
    Owner->>Net: State broadcast (op 0x12)

    Peer->>Net: Move "x|y" (op 0x11)
    Net->>Owner: Move arrives
    Owner->>Owner: Validate · Apply · AdvanceTurn
    Owner->>Net: State broadcast
    Net->>Peer: Authoritative state

    Note over Owner,Peer: Game ends
    Owner->>Owner: AwardLeaderboard()
    Peer->>Peer: AwardLeaderboard()
    Owner-->>LB: SubmitScore(1) [if winner]
    Peer-->>LB: SubmitScore(1) [if winner]
    Owner->>LB: RefreshSoon (1s/3s/6s)
    Peer->>LB: RefreshSoon (1s/3s/6s)
    LB-->>Owner: OnLeaderboardRefreshed(entries)
    LB-->>Peer: OnLeaderboardRefreshed(entries)
```

---

## Iteration Log

### Iteration 1 — Bootstrap & Authentication
- Created Unity project; installed PlayFab SDK + Party SDK.
- Built `AuthService` with anonymous `LoginWithCustomID`, persisted device ID via `PlayerPrefs`.
- Captured entity token / EntityId / EntityType for downstream services.
- Created `DebugUI` shell with status line and minimal menu scaffolding.

### Iteration 2 — Display Name
- Added `DisplayNameService`: prompts for/persists a name; calls `UpdateUserTitleDisplayName`.
- Falls back to `Player_<3-char EntityId suffix>` if PlayFab rejects duplicates.
- Wired display name into login flow.

### Iteration 3 — Lobby Service
- `LobbyService` with Create / Join / Leave via PlayFab Lobby API.
- `OnLobbyChanged` event; FetchLobby dump of members and owner.
- Best-effort `LeaveLobby` on `OnApplicationQuit` / `OnDestroy`.

### Iteration 4 — PlayFab Party Integration
- `PartyService` initializes Party SDK, runs `DoWork` pump, manages local user + endpoints.
- Owner creates network, publishes descriptor in lobby's `SearchData["partyDescriptor"]`.
- Non-owners auto-join when they observe the descriptor.

### Iteration 5 — Chat
- Reliable text-message channel over Party.
- In-UI chat panel with scrollback; display-name resolution from `EntityNames` cache.
- `Enter` to send.

### Iteration 6 — Matchmaking
- `MatchmakingService`: `CreateMatchmakingTicket`, ticket polling, `GetMatch`.
- Auto-chains into Lobby + Party: host creates lobby, others find and join by `MatchId`.
- Initial host election: lowest entity ID alphabetically.

### Iteration 7 — Game Framework
- `MiniGameBase` lifecycle: `OnGameStart` / `OnGameStop` / `OnGameMessage`.
- `GameManager` registers game factories, swaps active game, routes Party messages by `IdByte`.
- Per-game binary wire protocol convention.

### Iteration 8 — Tag (Mini-Game #1)
- Real-time multiplayer Tag with WASD/arrow input.
- Owner-as-referee pattern: validates "tagged" events, broadcasts authoritative state.
- "It" indicator, score per tag, win condition (first to N).

### Iteration 9 — Pong (Mini-Game #2)
- Two-paddle Pong; owner runs ball physics; non-owner sends paddle Y.
- Score-to-win, on-screen scoreboard, winner overlay.
- Owner = left paddle, joiner = right paddle (no perspective flip).

### Iteration 10 — Leaderboard Service
- `LeaderboardService` with `highScore` Player Statistic (Max-aggregated).
- `SubmitScore(int delta)` semantics: read current stat at login, accumulate locally, submit absolute.
- `GetLeaderboard` for top N; logged to console.

### Iteration 11 — UI Polish: Leaderboard Panel
- Added side-panel leaderboard rendering on the Debug UI.
- Iterated chat/leaderboard split: 9:1 → 85:15.
- Built 3-column table layout (Rank | Player | Score) with header row + divider.
- Truncated long names to 18 chars with `…`.

### Iteration 12 — Mouse-Only Menus
- Removed every `Input.GetKey*` keyboard handler from menu services.
- Stripped `"X — "` keybind prefixes from button labels.
- Removed Ready toggle, Test Message, Purge My Lobbies (now redundant with shutdown auto-leave).
- Renamed Party menu to mirror Lobby: Create / Join / Leave.

### Iteration 13 — Black Backgrounds
- Game area background → black.
- Chat panel background → black.

### Iteration 14 — Third Mini-Game (3 attempts)
- **14a — Click Race** (id 0x30): 12-round target-click race; rejected as "boring."
- **14b — Snake Battle** (id 0x40): 24×16 grid, 7Hz tick, owner-simulated, last-alive wins; rejected.
- **14c — Reversi** (id 0x40): 8×8 Othello, turn-based, owner=Black plays first, full move validation, flip logic, auto-pass, end-state detection, legal-move highlights. **Kept.**

### Iteration 15 — Leaderboard Bug Fixes
- **Bug 1**: `highScore` is Max-aggregated → `SubmitScore(1)` stayed stuck at 1.
  - Fix: delta semantics — read current value at login, accumulate locally, submit absolute.
- **Bug 2**: Leaderboard never refreshed after a peer's win.
  - Fix: `OnLeaderboardRefreshed` event on `LeaderboardService`; UI subscribes and renders payload directly.
- **Bug 3**: Owner doesn't auto-refresh when non-owner wins.
  - Fix: `AwardLeaderboard` helper called on every client at game-end; winner submits, everyone calls `RefreshSoon`.
- **Bug 4**: Infinite refresh loop (`FetchTop` fired event → handler called `FetchTop` again → throttled).
  - Fix: split events — `OnScoreSubmitted` fires only from submit; `OnLeaderboardRefreshed(entries)` fires only from fetch and carries data.
- **Bug 5**: PlayFab leaderboard read-after-write is eventually consistent → owner's first fetch returned stale data.
  - Fix: `RefreshSoon` polls 3 times (+1s, +3s, +6s) to ride out the consistency window.
- Unified pattern across Tag, Pong, Reversi.

### Iteration 16 — Host Rotation
- Switched per-match host election from "lowest EntityId" (always same player) to `SHA1(MatchId + "|" + EntityId)`-sorted lowest.
- Same deterministic decision on every client without coordination, but rotates across matches.
