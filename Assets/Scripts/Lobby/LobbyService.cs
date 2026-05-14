using System.Collections.Generic;
using PlayFab;
using PlayFab.ClientModels;
using PlayFab.MultiplayerModels;
using UnityEngine;

/// <summary>
/// Minimal interactive Lobby client.
///
/// Keyboard:
///   C - Create a lobby (you become the owner)
///   J - Join the most recently advertised lobby (paste a connection string)
///   L - Leave the current lobby
///   R - Toggle ready state (member property)
///
/// The "connection string" is what one client logs after creating a lobby.
/// Paste it into the joinConnectionString field on a SECOND Unity instance
/// before pressing J.
///
/// Notes
/// - Lobby uses PlayFab's Entity system. After ClientAPI login, the SDK
///   already has the title_player_account entity + token, so we just need
///   to pass an EntityKey (Id, Type) when the lobby APIs require it.
/// - For real games you'd also want to subscribe to lobby change
///   notifications via PubSub so all members are kept in sync. We'll do
///   that in a later step; for now we poll with GetLobby on demand.
/// </summary>
public class LobbyService : MonoBehaviour
{
    [Header("Configuration")]
    [SerializeField] private uint maxMembers = 4;

    [Header("Joining (paste from another instance's create log, OR leave blank to auto-read from temp file)")]
    [SerializeField] private string joinConnectionString = "";

    // Shared handoff file: Player 1 writes the connection string here on Create,
    // Player 2 reads it on Join. Works across MPPM virtual players because
    // they share the OS temp directory.
    static string HandoffFile =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "playfab_learn_lobby_cs.txt");

    string _currentLobbyId;
    string _currentConnectionString;

    // Exposed so other services (e.g., PartyService) can read/write lobby state.
    public static string CurrentLobbyId { get; private set; }
    public static string OwnerEntityId  { get; private set; }
    public static Dictionary<string, string> CurrentLobbyData { get; private set; } = new();
    public static System.Action OnLobbyChanged;

    PlayFab.MultiplayerModels.EntityKey Me =>
        new PlayFab.MultiplayerModels.EntityKey
        {
            Id   = AuthService.EntityId,
            Type = AuthService.EntityType   // "title_player_account"
        };

    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    void HandleLogin(LoginResult _)
    {
        // Each new run should start with a clean slate — wipe any stale
        // connection-string handoff file from a previous play session.
        try
        {
            if (System.IO.File.Exists(HandoffFile))
            {
                System.IO.File.Delete(HandoffFile);
                Debug.Log("[Lobby] 🧹 Cleared stale handoff file from previous run.");
            }
        }
        catch { /* non-fatal */ }

        Debug.Log("[Lobby] Ready.");
    }

    // ── CREATE ──────────────────────────────────────────────────────────
    public void CreateLobby()
    {
        var request = new CreateLobbyRequest
        {
            MaxPlayers   = maxMembers,
            Owner        = Me,
            OwnerMigrationPolicy = OwnerMigrationPolicy.Automatic,
            AccessPolicy = AccessPolicy.Public,
            UseConnections = true,            // required for join via connection string
            Members = new List<Member>
            {
                new Member { MemberEntity = Me }
            },
            // Shared lobby data (visible to all members)
            LobbyData = new Dictionary<string, string>
            {
                { "mapName",  "forest" },
                { "gameMode", "coop"   }
            }
        };

        PlayFabMultiplayerAPI.CreateLobby(request,
            r =>
            {
                _currentLobbyId          = r.LobbyId;
                _currentConnectionString = r.ConnectionString;
                CurrentLobbyId           = r.LobbyId;

                try
                {
                    System.IO.File.WriteAllText(HandoffFile, r.ConnectionString);
                    Debug.Log($"[Lobby] 💾 Connection string written to: {HandoffFile}");
                }
                catch (System.Exception ex)
                {
                    Debug.LogWarning($"[Lobby] Could not write handoff file: {ex.Message}");
                }

                Debug.Log($"[Lobby] ✅ Created lobby {r.LobbyId}");
                Debug.Log($"[Lobby] 📋 Connection string:");
                Debug.Log($"        {r.ConnectionString}");
                FetchLobby();
            },
            err => Debug.LogError($"[Lobby] ❌ Create failed: {err.GenerateErrorReport()}"));
    }

    // ── JOIN ────────────────────────────────────────────────────────────
    public void JoinLobby()
    {
        // Prefer the Inspector value if set, otherwise auto-read from the
        // shared handoff file written by the creator instance.
        string cs = joinConnectionString;
        if (string.IsNullOrWhiteSpace(cs))
        {
            try
            {
                if (System.IO.File.Exists(HandoffFile))
                {
                    cs = System.IO.File.ReadAllText(HandoffFile).Trim();
                    Debug.Log($"[Lobby] 📥 Read connection string from {HandoffFile}");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[Lobby] Could not read handoff file: {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(cs))
        {
            Debug.LogWarning("[Lobby] No connection string available. Press C on another client first.");
            return;
        }

        var request = new JoinLobbyRequest
        {
            ConnectionString = cs.Trim(),
            MemberEntity     = Me
        };

        PlayFabMultiplayerAPI.JoinLobby(request,
            r =>
            {
                _currentLobbyId          = r.LobbyId;
                _currentConnectionString = cs.Trim();
                CurrentLobbyId           = r.LobbyId;
                Debug.Log($"[Lobby] ✅ Joined lobby {r.LobbyId}");
                FetchLobby();
            },
            err =>
            {
                if (err.ErrorMessage != null && err.ErrorMessage.Contains("already a member"))
                {
                    Debug.LogWarning("[Lobby] You're already a member of this lobby. " +
                                     "If this is a stale state, press L to leave then J again. " +
                                     "If you're the owner, just press F to refresh.");
                }
                else
                {
                    Debug.LogError($"[Lobby] ❌ Join failed: {err.GenerateErrorReport()}");
                }
            });
    }

    // ── LEAVE ───────────────────────────────────────────────────────────
    public void LeaveLobby()
    {
        if (string.IsNullOrEmpty(_currentLobbyId))
        {
            Debug.LogWarning("[Lobby] Not in a lobby.");
            return;
        }

        var request = new LeaveLobbyRequest
        {
            LobbyId      = _currentLobbyId,
            MemberEntity = Me
        };

        PlayFabMultiplayerAPI.LeaveLobby(request,
            _ =>
            {
                Debug.Log($"[Lobby] 👋 Left lobby {_currentLobbyId}");
                _currentLobbyId          = null;
                _currentConnectionString = null;
                CurrentLobbyId           = null;
                CurrentLobbyData         = new Dictionary<string, string>();
                OwnerEntityId            = null;
                OnLobbyChanged?.Invoke();
            },
            err => Debug.LogError($"[Lobby] ❌ Leave failed: {err.GenerateErrorReport()}"));
    }

    // Fire a best-effort LeaveLobby on app shutdown so our membership doesn't
    // linger server-side and push us toward the per-player lobby cap.
    void OnApplicationQuit()
    {
        TryLeaveOnShutdown("OnApplicationQuit");
    }

    void OnDestroy()
    {
        TryLeaveOnShutdown("OnDestroy");
    }

    void TryLeaveOnShutdown(string source)
    {
        if (string.IsNullOrEmpty(_currentLobbyId)) return;
        if (Me == null || string.IsNullOrEmpty(Me.Id)) return;

        Debug.Log($"[Lobby] 🚪 {source}: leaving lobby {_currentLobbyId}");
        try
        {
            PlayFabMultiplayerAPI.LeaveLobby(new LeaveLobbyRequest
            {
                LobbyId      = _currentLobbyId,
                MemberEntity = Me
            },
            _   => { /* fire-and-forget; app is shutting down */ },
            err => Debug.LogWarning($"[Lobby] Shutdown leave failed: {err.GenerateErrorReport()}"));
        }
        catch (System.Exception ex)
        {
            Debug.LogWarning($"[Lobby] Shutdown leave threw: {ex.Message}");
        }
    }

    // ── INSPECT ─────────────────────────────────────────────────────────
    public void FetchLobby()
    {
        if (string.IsNullOrEmpty(_currentLobbyId)) return;

        PlayFabMultiplayerAPI.GetLobby(new GetLobbyRequest { LobbyId = _currentLobbyId },
            r =>
            {
                var l = r.Lobby;
                OwnerEntityId    = l.Owner?.Id;
                CurrentLobbyData = l.LobbyData != null
                    ? new Dictionary<string, string>(l.LobbyData)
                    : new Dictionary<string, string>();

                Debug.Log($"[Lobby] 🔎 {l.LobbyId}  members={l.Members.Count}/{l.MaxPlayers}  owner={l.Owner?.Id}");
                if (l.LobbyData != null)
                    foreach (var kv in l.LobbyData)
                        Debug.Log($"   data: {kv.Key} = {kv.Value}");
                foreach (var m in l.Members)
                {
                    Debug.Log($"   member: {m.MemberEntity.Id}");
                }

                OnLobbyChanged?.Invoke();
            },
            err => Debug.LogError($"[Lobby] ❌ Get failed: {err.GenerateErrorReport()}"));
    }

    // ── UPDATE SHARED LOBBY DATA (owner only in our flow) ───────────────
    public void UpdateSharedLobbyData(Dictionary<string, string> data)
    {
        if (string.IsNullOrEmpty(_currentLobbyId))
        {
            Debug.LogWarning("[Lobby] Not in a lobby; cannot update shared data.");
            return;
        }

        var request = new UpdateLobbyRequest
        {
            LobbyId      = _currentLobbyId,
            MemberEntity = Me,
            LobbyData    = data
        };

        PlayFabMultiplayerAPI.UpdateLobby(request,
            _ =>
            {
                Debug.Log($"[Lobby] 📝 Shared lobby data updated ({data.Count} key(s)).");
                FetchLobby();
            },
            err => Debug.LogError($"[Lobby] ❌ UpdateSharedLobbyData failed: {err.GenerateErrorReport()}"));
    }

    // ── MATCHMAKING INTEGRATION ─────────────────────────────────────────
    // Host flow: create a lobby tagged with the MatchId in SearchData so
    // peers can FindLobbies by it.
    public void CreateLobbyForMatch(string matchId, System.Action onCreated = null)
    {
        var request = new CreateLobbyRequest
        {
            MaxPlayers   = maxMembers,
            Owner        = Me,
            OwnerMigrationPolicy = OwnerMigrationPolicy.None, // required when UseConnections=false
            AccessPolicy = AccessPolicy.Public,
            UseConnections = false, // makes lobby instantly searchable without PubSub
            Members = new List<Member> { new Member { MemberEntity = Me } },
            LobbyData = new Dictionary<string, string>
            {
                { "matchId", matchId }
            },
            // Searchable string keys (string_key1..string_key30). We tag the
            // lobby with the MatchId so guests can FindLobbies by it.
            SearchData = new Dictionary<string, string>
            {
                { "string_key1", matchId }
            }
        };

        PlayFabMultiplayerAPI.CreateLobby(request,
            r =>
            {
                _currentLobbyId          = r.LobbyId;
                _currentConnectionString = r.ConnectionString;
                CurrentLobbyId           = r.LobbyId;
                Debug.Log($"[Lobby] ✅ Created lobby {r.LobbyId} for match {matchId}");
                FetchLobby();
                onCreated?.Invoke();
            },
            err => Debug.LogError($"[Lobby] ❌ CreateLobbyForMatch failed: {err.GenerateErrorReport()}"));
    }

    // Guest flow: poll FindLobbies until our match's lobby shows up
    // (creation + indexing race), then JoinLobby via its connection string.
    public void FindAndJoinLobbyByMatch(string matchId, int maxAttempts = 8, float retryDelay = 2f)
    {
        StartCoroutine(FindAndJoinLobbyByMatch_Co(matchId, maxAttempts, retryDelay));
    }

    System.Collections.IEnumerator FindAndJoinLobbyByMatch_Co(string matchId, int maxAttempts, float retryDelay)
    {
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            bool done = false;
            string foundCs = null;

            var request = new FindLobbiesRequest
            {
                Filter = $"string_key1 eq '{matchId}'"
            };

            PlayFabMultiplayerAPI.FindLobbies(request,
                r =>
                {
                    if (r.Lobbies != null && r.Lobbies.Count > 0)
                        foundCs = r.Lobbies[0].ConnectionString;
                    done = true;
                },
                err =>
                {
                    Debug.LogError($"[Lobby] ❌ FindLobbies failed: {err.GenerateErrorReport()}");
                    done = true;
                });

            while (!done) yield return null;

            if (!string.IsNullOrEmpty(foundCs))
            {
                Debug.Log($"[Lobby] 🔍 Found lobby for match {matchId} on attempt {attempt}. Joining...");
                joinConnectionString = foundCs;
                JoinLobby();
                joinConnectionString = "";
                yield break;
            }

            Debug.Log($"[Lobby] 🔍 Attempt {attempt}/{maxAttempts}: lobby not yet indexed. Retrying in {retryDelay}s...");
            yield return new WaitForSeconds(retryDelay);
        }

        Debug.LogError($"[Lobby] ❌ Could not find lobby for match {matchId} after {maxAttempts} attempts.");
    }
}
