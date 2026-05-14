using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using PlayFab;
using PlayFab.ClientModels;
using PlayFab.MultiplayerModels;
using UnityEngine;

/// <summary>
/// PlayFab Matchmaking — finds peers automatically via a queue.
///
/// Flow:
///   1. M = Create a ticket in the queue (with our entity).
///   2. We poll GetMatchmakingTicket every PollSeconds.
///   3. When status = "Matched", we call GetMatch to get the player list,
///      then log the result. (Connecting after match is your job — use
///      the C/J/P/N keys as before.)
///   4. K = Cancel the in-flight ticket.
///
/// Important: the queue name must exist in Game Manager → Multiplayer →
/// Matchmaking → Queues. We default to "learn-1v1" (match size 2..2).
/// </summary>
public class MatchmakingService : MonoBehaviour
{
    [Tooltip("Must match a queue defined in Game Manager.")]
    public string QueueName = "learn-1v1";

    [Tooltip("How often (seconds) to poll the matchmaking ticket.")]
    public float PollSeconds = 6f;

    [Tooltip("Give-up timeout for ticket creation (seconds).")]
    public uint TicketTimeoutSeconds = 120;

    string _ticketId;
    float  _nextPollAt;
    bool   _polling;

    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    bool _readyForTickets;

    void HandleLogin(LoginResult _)
    {
        Debug.Log("[MM] Cleaning up any stale tickets...");
        // Clean up any stale tickets from previous sessions so we don't hit
        // "User is a member of too many tickets." Block FindMatch until done
        // so a fast click doesn't race the cleanup.
        CancelAllMyTickets(onDone: () =>
        {
            _readyForTickets = true;
            Debug.Log("[MM] Ready.");
        });
    }

    void CancelAllMyTickets(System.Action onDone = null)
    {
        var request = new CancelAllMatchmakingTicketsForPlayerRequest
        {
            QueueName = QueueName,
            Entity = new PlayFab.MultiplayerModels.EntityKey
            {
                Id   = AuthService.EntityId,
                Type = AuthService.EntityType
            }
        };

        PlayFabMultiplayerAPI.CancelAllMatchmakingTicketsForPlayer(request,
            _ =>
            {
                Debug.Log("[MM] 🧹 Cleaned up any stale tickets.");
                onDone?.Invoke();
            },
            err =>
            {
                Debug.LogWarning($"[MM] Cleanup warning (often harmless): {err.ErrorMessage}");
                onDone?.Invoke();
            });
    }

    void Update()
    {
        if (_polling && Time.time >= _nextPollAt)
        {
            _nextPollAt = Time.time + PollSeconds;
            PollTicket();
        }
    }

    public void FindMatch()
    {
        if (!AuthService.IsLoggedIn)
        {
            Debug.LogWarning("[MM] Not logged in.");
            return;
        }
        if (!_readyForTickets)
        {
            Debug.LogWarning("[MM] Still cleaning up stale tickets — try again in a moment.");
            return;
        }
        if (!string.IsNullOrEmpty(_ticketId))
        {
            Debug.LogWarning($"[MM] Already have a ticket: {_ticketId}");
            return;
        }

        var request = new CreateMatchmakingTicketRequest
        {
            // The "creator" describes ME. The Entity is our title_player_account.
            // Attributes are arbitrary JSON — the queue's rules read these.
            // We have no rules in our queue, but PlayFab still requires the field.
            Creator = new MatchmakingPlayer
            {
                Entity = new PlayFab.MultiplayerModels.EntityKey
                {
                    Id   = AuthService.EntityId,
                    Type = AuthService.EntityType
                },
                Attributes = new MatchmakingPlayerAttributes
                {
                    DataObject = new { } // no attributes for now
                }
            },
            GiveUpAfterSeconds = (int)TicketTimeoutSeconds,
            QueueName = QueueName
        };

        Debug.Log($"[MM] 🎫 Creating ticket in queue '{QueueName}'...");
        PlayFabMultiplayerAPI.CreateMatchmakingTicket(request,
            r =>
            {
                _ticketId   = r.TicketId;
                _polling    = true;
                _nextPollAt = Time.time + PollSeconds;
                Debug.Log($"[MM] ✅ Ticket created: {_ticketId}. Polling every {PollSeconds}s...");
            },
            err => Debug.LogError($"[MM] ❌ CreateTicket failed: {err.GenerateErrorReport()}"));
    }

    void PollTicket()
    {
        if (string.IsNullOrEmpty(_ticketId)) { _polling = false; return; }

        var request = new GetMatchmakingTicketRequest
        {
            QueueName = QueueName,
            TicketId  = _ticketId
        };

        PlayFabMultiplayerAPI.GetMatchmakingTicket(request,
            r =>
            {
                Debug.Log($"[MM] ⏳ Ticket status: {r.Status}");
                switch (r.Status)
                {
                    case "Matched":
                        _polling = false;
                        FetchMatch(r.MatchId);
                        break;
                    case "Canceled":
                    case "Cancelled":
                        _polling = false;
                        Debug.Log("[MM] 🚫 Ticket canceled.");
                        _ticketId = null;
                        break;
                    // "WaitingForPlayers", "WaitingForMatch", "WaitingForServer" → keep polling.
                }
            },
            err =>
            {
                Debug.LogError($"[MM] ❌ Poll failed: {err.GenerateErrorReport()}");
                _polling = false;
                _ticketId = null;
            });
    }

    void FetchMatch(string matchId)
    {
        var request = new GetMatchRequest
        {
            QueueName              = QueueName,
            MatchId                = matchId,
            ReturnMemberAttributes = true
        };

        PlayFabMultiplayerAPI.GetMatch(request,
            r =>
            {
                Debug.Log($"[MM] ✨ MATCHED! MatchId={r.MatchId}  Members={r.Members.Count}");

                // Pick the host deterministically per-match: the member whose
                // hash(matchId + entityId) is lowest wins. Same result on every
                // client (no coordination needed), but rotates across matches
                // so the same player isn't always host.
                var ids = new List<string>();
                foreach (var m in r.Members) ids.Add(m.Entity.Id);
                ids.Sort((a, b) => string.CompareOrdinal(
                    HostHash(r.MatchId, a),
                    HostHash(r.MatchId, b)));
                string hostId = ids[0];
                bool iAmHost = hostId == AuthService.EntityId;

                foreach (var m in r.Members)
                {
                    var marker = m.Entity.Id == AuthService.EntityId ? " (me)" : "";
                    var role   = m.Entity.Id == hostId ? " [HOST]" : "";
                    Debug.Log($"[MM]   member: entity={m.Entity.Id}{marker}{role}");
                }

                _ticketId = null;

                var lobbySvc = GetComponent<LobbyService>();
                var partySvc = GetComponent<PartyService>();
                if (lobbySvc == null || partySvc == null)
                {
                    Debug.LogWarning("[MM] LobbyService or PartyService not on this GameObject — skipping auto-chain.");
                    return;
                }

                if (iAmHost)
                {
                    Debug.Log("[MM] 🛠 I'm the host — creating lobby + Party network for this match.");
                    lobbySvc.CreateLobbyForMatch(r.MatchId, onCreated: () => partySvc.CreateAndAdvertise());
                }
                else
                {
                    Debug.Log("[MM] 🧭 I'm a guest — finding the host's lobby...");
                    lobbySvc.FindAndJoinLobbyByMatch(r.MatchId);
                    // Once joined, PartyService will auto-join the advertised network
                    // via its LobbyService.OnLobbyChanged subscription.
                }
            },
            err =>
            {
                Debug.LogError($"[MM] ❌ GetMatch failed: {err.GenerateErrorReport()}");
                _ticketId = null;
            });
    }

    public void CancelTicket()
    {
        if (string.IsNullOrEmpty(_ticketId))
        {
            Debug.LogWarning("[MM] No ticket to cancel.");
            return;
        }

        var request = new CancelMatchmakingTicketRequest
        {
            QueueName = QueueName,
            TicketId  = _ticketId
        };

        PlayFabMultiplayerAPI.CancelMatchmakingTicket(request,
            _ =>
            {
                Debug.Log($"[MM] 🚫 Cancel sent for {_ticketId}");
                _polling = false;
                _ticketId = null;
            },
            err => Debug.LogError($"[MM] ❌ Cancel failed: {err.GenerateErrorReport()}"));
    }

    // Stable hex hash of (matchId | entityId). Used to pick a host that varies
    // by match but is computed identically on every client without coordination.
    static string HostHash(string matchId, string entityId)
    {
        using var sha = SHA1.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes((matchId ?? "") + "|" + (entityId ?? "")));
        var sb = new StringBuilder(bytes.Length * 2);
        for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }
}
