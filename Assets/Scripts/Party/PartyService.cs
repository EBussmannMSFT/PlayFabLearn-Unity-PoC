using PlayFab.ClientModels;
using PlayFab.Party;
using UnityEngine;

/// <summary>
/// Bridges PlayFab Lobby ↔ PlayFab Party (a.k.a. PlayFabMultiplayerManager).
///
/// Flow:
///   1. Both clients log in and join the same Lobby (handled by LobbyService).
///   2. The lobby OWNER presses P → CreateAndJoinNetwork() → on
///      OnNetworkJoined, the network id is written to Lobby data under the
///      key "partyNetworkId".
///   3. Other lobby MEMBERS press N → reads "partyNetworkId" from Lobby data
///      → JoinNetwork(id).
///   4. Both clients then fire OnNetworkJoined and OnRemotePlayerJoined.
///
/// Keyboard:
///   P - (Owner) Create + advertise a Party network
///   N - (Member) Join the Party network advertised by the owner
///   X - Leave the Party network
///
/// PlayFabMultiplayerManager is a high-level wrapper around the native
/// Party SDK. It auto-initializes after PlayFab login, ticks itself, and
/// surfaces events as plain C# events.
/// </summary>
public class PartyService : MonoBehaviour
{
    const string PartyNetworkKey = "partyNetworkId";
    const string ChatPrefix = "CHAT|";
    const string GamePrefix = "GAME|";
    const string WhoPrefix  = "WHO|";

    /// <summary>Maps Party entity id → display name. Populated as players announce themselves.</summary>
    public static readonly System.Collections.Generic.Dictionary<string, string> EntityNames
        = new System.Collections.Generic.Dictionary<string, string>();

    /// <summary>Returns the display name for an entity id, or the entity id itself if unknown.</summary>
    public static string ResolveName(string entityId)
    {
        if (string.IsNullOrEmpty(entityId)) return "—";
        if (EntityNames.TryGetValue(entityId, out var n) && !string.IsNullOrEmpty(n)) return n;
        return entityId;
    }

    /// <summary>
    /// Fires when a chat message is received from another player.
    /// Args: senderDisplayName, text.
    /// </summary>
    public static event System.Action<string, string> OnChatReceived;

    /// <summary>
    /// Fires when a game-channel message is received. Args: senderEntityId, payloadBytes.
    /// </summary>
    public static event System.Action<string, byte[]> OnGameMessageReceived;

    /// <summary>True once we have joined a Party network (host or guest).</summary>
    public bool IsInNetwork => _inNetwork;

    PlayFabMultiplayerManager _mgr;
    bool _inNetwork;

    void OnEnable()
    {
        PlayFabEvents.OnLoginSucceeded += HandleLogin;
        LobbyService.OnLobbyChanged += HandleLobbyChanged;
    }

    void OnDisable()
    {
        PlayFabEvents.OnLoginSucceeded -= HandleLogin;
        LobbyService.OnLobbyChanged -= HandleLobbyChanged;

        if (_mgr != null)
        {
            _mgr.OnNetworkJoined        -= OnNetworkJoined;
            _mgr.OnNetworkLeft          -= OnNetworkLeft;
            _mgr.OnRemotePlayerJoined   -= OnRemotePlayerJoined;
            _mgr.OnRemotePlayerLeft     -= OnRemotePlayerLeft;
            _mgr.OnError                -= OnError;
            _mgr.OnDataMessageReceived  -= OnDataMessageReceived;
        }
    }

    void HandleLogin(LoginResult _)
    {
        _mgr = PlayFabMultiplayerManager.Get();
        _mgr.LogLevel = PlayFabMultiplayerManager.LogLevelType.Minimal;
        _mgr.OnNetworkJoined      += OnNetworkJoined;
        _mgr.OnNetworkLeft        += OnNetworkLeft;
        _mgr.OnRemotePlayerJoined += OnRemotePlayerJoined;
        _mgr.OnRemotePlayerLeft   += OnRemotePlayerLeft;
        _mgr.OnError              += OnError;
        _mgr.OnDataMessageReceived += OnDataMessageReceived;

        Debug.Log("[Party] Ready.");
    }

    /// <summary>
    /// Send a chat message to all players in the Party network.
    /// Wire-format: "CHAT|<senderDisplayName>|<text>".
    /// Returns false if not connected.
    /// </summary>
    public bool SendChat(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (_mgr == null || !_inNetwork)
        {
            Debug.LogWarning("[Party] Cannot send chat — not in a network.");
            return false;
        }

        string sender = !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
            ? DisplayNameService.CurrentDisplayName
            : AuthService.CustomId;
        string wire = ChatPrefix + sender + "|" + text;
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(wire);
        _mgr.SendDataMessageToAllPlayers(payload);
        Debug.Log($"[Party] 💬 Sent chat from '{sender}': \"{text}\"");

        // Also surface our own message locally so the sender sees it in the chat UI.
        OnChatReceived?.Invoke(sender, text);
        return true;
    }

    /// <summary>
    /// Send a binary game-channel message to all players in the Party network.
    /// Wire-format: 5 ASCII bytes "GAME|" + payload.
    /// </summary>
    public bool SendGameMessage(byte[] payload)
    {
        if (payload == null || payload.Length == 0) return false;
        if (_mgr == null || !_inNetwork) return false;

        byte[] prefix = System.Text.Encoding.ASCII.GetBytes(GamePrefix);
        var buf = new byte[prefix.Length + payload.Length];
        System.Buffer.BlockCopy(prefix, 0, buf, 0, prefix.Length);
        System.Buffer.BlockCopy(payload, 0, buf, prefix.Length, payload.Length);
        _mgr.SendDataMessageToAllPlayers(buf);
        return true;
    }

    void OnDataMessageReceived(object sender, PlayFabPlayer from, byte[] buffer)
    {
        // Cheap "starts with GAME|" check on raw bytes so we don't UTF8-decode binary game payloads.
        if (buffer.Length >= 5
            && buffer[0] == (byte)'G' && buffer[1] == (byte)'A' && buffer[2] == (byte)'M'
            && buffer[3] == (byte)'E' && buffer[4] == (byte)'|')
        {
            int payloadLen = buffer.Length - 5;
            var payload = new byte[payloadLen];
            System.Buffer.BlockCopy(buffer, 5, payload, 0, payloadLen);
            OnGameMessageReceived?.Invoke(from?.EntityKey?.Id, payload);
            return;
        }

        string text = System.Text.Encoding.UTF8.GetString(buffer);

        if (text.StartsWith(WhoPrefix))
        {
            string who = text.Substring(WhoPrefix.Length);
            string id  = from?.EntityKey?.Id;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(who))
            {
                EntityNames[id] = who;
                Debug.Log($"[Party] 👤 {id} is '{who}'");
            }
            return;
        }

        if (text.StartsWith(ChatPrefix))
        {
            // CHAT|<sender>|<body>
            string body = text.Substring(ChatPrefix.Length);
            int sep = body.IndexOf('|');
            string who = sep > 0 ? body.Substring(0, sep) : "?";
            string msg = sep > 0 ? body.Substring(sep + 1) : body;
            string id  = from?.EntityKey?.Id;
            if (!string.IsNullOrEmpty(id) && who != "?") EntityNames[id] = who;
            Debug.Log($"[Party] 💬 Chat from {who}: \"{msg}\"");
            OnChatReceived?.Invoke(who, msg);
            return;
        }

        Debug.Log($"[Party] 📥 From entity={from?.EntityKey?.Id}: \"{text}\"");
    }

    // Auto-join the advertised Party network when we're a non-owner lobby member
    // and the owner has just published partyNetworkId.
    void HandleLobbyChanged()
    {
        if (_mgr == null) return;
        // If we left the lobby (no current lobby), also leave any Party network
        // we may still be in so the next match starts clean.
        if (string.IsNullOrEmpty(LobbyService.CurrentLobbyId))
        {
            if (_inNetwork)
            {
                Debug.Log("[Party] 🧹 Lobby is gone — leaving network for clean state.");
                _mgr.LeaveNetwork();
            }
            return;
        }

        if (_inNetwork) return;
        if (string.IsNullOrEmpty(LobbyService.OwnerEntityId)) return;
        if (LobbyService.OwnerEntityId == AuthService.EntityId) return; // I'm the owner — I'd be the one who creates the network
        if (!LobbyService.CurrentLobbyData.TryGetValue("partyNetworkId", out var nid) || string.IsNullOrEmpty(nid)) return;

        Debug.Log("[Party] 🤖 Auto-joining advertised network from lobby data...");
        _mgr.JoinNetwork(nid);
    }

    public void CreateAndAdvertise()
    {
        if (_mgr == null) { Debug.LogWarning("[Party] Manager not ready."); return; }
        if (_inNetwork)   { Debug.LogWarning("[Party] Already in a network."); return; }

        if (string.IsNullOrEmpty(LobbyService.CurrentLobbyId))
        {
            Debug.LogWarning("[Party] You must be in a lobby first (press C in the LobbyService).");
            return;
        }

        Debug.Log("[Party] Creating network...");
        _mgr.CreateAndJoinNetwork();
    }

    public void JoinAdvertised()
    {
        if (_mgr == null) { Debug.LogWarning("[Party] Manager not ready."); return; }
        if (_inNetwork)   { Debug.LogWarning("[Party] Already in a network."); return; }

        if (!LobbyService.CurrentLobbyData.TryGetValue(PartyNetworkKey, out var networkId)
            || string.IsNullOrEmpty(networkId))
        {
            Debug.LogWarning("[Party] No partyNetworkId in lobby data yet. Ask the owner to press P, then press F to refresh the lobby.");
            return;
        }

        Debug.Log($"[Party] Joining advertised network: {networkId}");
        _mgr.JoinNetwork(networkId);
    }

    public void LeaveNetwork()
    {
        if (_mgr == null || !_inNetwork) { Debug.LogWarning("[Party] Not in a network."); return; }
        Debug.Log("[Party] Leaving network...");
        _mgr.LeaveNetwork();
    }

    void OnNetworkJoined(object sender, string networkId)
    {
        _inNetwork = true;
        Debug.Log($"[Party] ✅ Joined network {networkId}");

        // Seed our own name in the shared map so UI can resolve "owner = me" instantly.
        if (!string.IsNullOrEmpty(AuthService.EntityId)
            && !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName))
        {
            EntityNames[AuthService.EntityId] = DisplayNameService.CurrentDisplayName;
        }
        BroadcastWho();

        bool iAmOwner = LobbyService.OwnerEntityId == AuthService.EntityId;
        if (iAmOwner)
        {
            var lobbySvc = GetComponent<LobbyService>();
            if (lobbySvc != null)
            {
                lobbySvc.UpdateSharedLobbyData(new System.Collections.Generic.Dictionary<string, string>
                {
                    { PartyNetworkKey, networkId }
                });
                Debug.Log("[Party] 📡 Advertised network in lobby data.");
            }
        }
    }

    void OnNetworkLeft(object sender, string networkId)
    {
        _inNetwork = false;
        EntityNames.Clear();
        Debug.Log($"[Party] 👋 Left network {networkId}");
    }

    void OnRemotePlayerJoined(object sender, PlayFabPlayer player)
    {
        Debug.Log($"[Party] 🟢 Remote player joined: entity={player.EntityKey?.Id}");
        // Re-announce so the new arrival learns our name (and we'll get theirs back).
        BroadcastWho();
    }

    void BroadcastWho()
    {
        if (_mgr == null || !_inNetwork) return;
        string display = !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
            ? DisplayNameService.CurrentDisplayName
            : (AuthService.CustomId ?? "player");
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(WhoPrefix + display);
        _mgr.SendDataMessageToAllPlayers(payload);
    }

    void OnRemotePlayerLeft(object sender, PlayFabPlayer player)
    {
        Debug.Log($"[Party] 🔴 Remote player left: entity={player.EntityKey?.Id}");
    }

    void OnError(object sender, PlayFabMultiplayerManagerErrorArgs args)
    {
        Debug.LogError($"[Party] ❌ {args.Code}: {args.Message}");
    }
}
