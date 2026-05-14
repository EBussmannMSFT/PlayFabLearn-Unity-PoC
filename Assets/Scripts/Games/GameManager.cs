using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Coordinates which mini-game is active. Owner-gated: only the lobby owner
/// can call StartGame/StopGame; both broadcast a GAME|start|... or
/// GAME|stop control message that all clients react to.
///
/// Wire-format on the GAME channel (see PartyService):
///   First byte = mini-game id byte (or 0xFF for control messages handled here).
///   Control opcodes (id=0xFF):
///     0x01  start <utf8 id>
///     0x02  stop
///
/// Every other (id, *) message is forwarded to the active MiniGame instance
/// matching that id byte.
/// </summary>
public class GameManager : MonoBehaviour
{
    public static GameManager Instance { get; private set; }

    /// <summary>Reference to PartyService (resolved on Awake).</summary>
    public PartyService Party { get; private set; }

    public MiniGameBase ActiveGame { get; private set; }
    public string       ActiveGameId => ActiveGame != null ? ActiveGame.Id : null;
    public string       ActiveGameDisplay => ActiveGame != null ? ActiveGame.DisplayName : null;

    /// <summary>Fires whenever ActiveGame changes (started, stopped, swapped).</summary>
    public static event System.Action OnActiveGameChanged;

    // The set of registered game prototypes keyed by their string id.
    readonly Dictionary<string, System.Func<MiniGameBase>> _factories =
        new Dictionary<string, System.Func<MiniGameBase>>();

    const byte CtlIdByte = 0xFF;
    const byte CtlStart  = 0x01;
    const byte CtlStop   = 0x02;

    void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
        Party = GetComponent<PartyService>();

        // Register games.
        _factories[TagGame.GameId]      = () => gameObject.AddComponent<TagGame>();
        _factories[PongGame.GameId]     = () => gameObject.AddComponent<PongGame>();
        _factories[ReversiGame.GameId]  = () => gameObject.AddComponent<ReversiGame>();
    }

    void OnEnable()
    {
        PartyService.OnGameMessageReceived += HandleNetMessage;
    }

    void OnDisable()
    {
        PartyService.OnGameMessageReceived -= HandleNetMessage;
        if (Instance == this) Instance = null;
    }

    public bool AmOwner =>
        !string.IsNullOrEmpty(LobbyService.OwnerEntityId)
        && LobbyService.OwnerEntityId == AuthService.EntityId;

    /// <summary>True if at least one Party connection exists (we and remote(s) are joined).</summary>
    public bool CanStart =>
        Party != null && Party.IsInNetwork && !string.IsNullOrEmpty(LobbyService.OwnerEntityId);

    /// <summary>
    /// Owner-only. Starts the requested game locally AND broadcasts to all
    /// other Party members so they can spin up the same game.
    /// </summary>
    public void StartGame(string gameId)
    {
        if (!AmOwner)
        {
            Debug.LogWarning($"[GameMgr] Only the lobby owner can start a game (you're not the owner).");
            return;
        }
        if (!CanStart)
        {
            Debug.LogWarning($"[GameMgr] Cannot start — not connected to Party network yet.");
            return;
        }
        if (!_factories.ContainsKey(gameId))
        {
            Debug.LogWarning($"[GameMgr] Unknown game id '{gameId}'.");
            return;
        }
        StartGameLocal(gameId);
        BroadcastStart(gameId);
    }

    /// <summary>Owner-only. Stops any active game locally AND broadcasts.</summary>
    public void StopGame()
    {
        if (!AmOwner)
        {
            Debug.LogWarning("[GameMgr] Only the lobby owner can stop a game.");
            return;
        }
        StopGameLocal();
        BroadcastStop();
    }

    void StartGameLocal(string gameId)
    {
        if (ActiveGame != null) StopGameLocal();
        if (!_factories.TryGetValue(gameId, out var factory)) return;

        ActiveGame = factory();
        var arena = DebugUI.GameAreaRect;
        if (arena == null)
        {
            Debug.LogError("[GameMgr] DebugUI.GameAreaRect is null — UI not built yet?");
            Destroy(ActiveGame);
            ActiveGame = null;
            return;
        }
        Debug.Log($"[GameMgr] ▶ Starting '{gameId}' (owner={AmOwner})");
        ActiveGame.Begin(arena, AmOwner);
        OnActiveGameChanged?.Invoke();
    }

    void StopGameLocal()
    {
        if (ActiveGame == null) return;
        Debug.Log($"[GameMgr] ⏹ Stopping '{ActiveGame.Id}'");
        ActiveGame.End();
        Destroy(ActiveGame);
        ActiveGame = null;
        OnActiveGameChanged?.Invoke();
    }

    void BroadcastStart(string gameId)
    {
        var idBytes = System.Text.Encoding.UTF8.GetBytes(gameId);
        var payload = new byte[2 + idBytes.Length];
        payload[0] = CtlIdByte;
        payload[1] = CtlStart;
        System.Buffer.BlockCopy(idBytes, 0, payload, 2, idBytes.Length);
        Party.SendGameMessage(payload);
    }

    void BroadcastStop()
    {
        Party.SendGameMessage(new byte[] { CtlIdByte, CtlStop });
    }

    void HandleNetMessage(string fromEntity, byte[] payload)
    {
        if (payload == null || payload.Length < 1) return;

        byte idByte = payload[0];

        if (idByte == CtlIdByte)
        {
            if (payload.Length < 2) return;
            byte op = payload[1];
            switch (op)
            {
                case CtlStart:
                    string id = System.Text.Encoding.UTF8.GetString(payload, 2, payload.Length - 2);
                    Debug.Log($"[GameMgr] ◀ Owner started '{id}'");
                    StartGameLocal(id);
                    break;
                case CtlStop:
                    Debug.Log("[GameMgr] ◀ Owner stopped game");
                    StopGameLocal();
                    break;
            }
            return;
        }

        if (ActiveGame != null && ActiveGame.IdByte == idByte)
        {
            // Slice off the id byte; pass [opcode, ...payload]
            var rest = new byte[payload.Length - 1];
            System.Buffer.BlockCopy(payload, 1, rest, 0, rest.Length);
            ActiveGame.OnGameMessage(fromEntity, rest);
        }
    }

    /// <summary>List of game ids registered (for the UI).</summary>
    public IEnumerable<string> RegisteredGameIds => _factories.Keys;
}
