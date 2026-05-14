using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Cursor Tag mini-game.
///
/// Each player controls a colored square in the arena with WASD or arrow keys.
/// One player is "it" (red); the others (blue) accumulate +1 survival point
/// every second they are NOT it. First to 10 wins → +1 highScore on PlayFab.
///
/// Networking model: lobby OWNER is the referee.
///   - Every client streams its own normalized position (~10 Hz).
///   - Owner runs collision tests; when "it" overlaps a non-it, the tag passes.
///   - Owner awards survival points and declares the winner.
///   - All authoritative state ("it", scores, winner) is broadcast by the owner.
///
/// Wire-format on the GAME channel (all UTF-8, after the id-byte+opcode):
///   0x10 hello   "<displayName>"                  any → all
///   0x11 pos     "<x>|<y>"                        any → all (sender from PartyService)
///   0x12 it      "<entityId>"                     owner → all
///   0x13 score   "<entityId>|<points>"            owner → all
///   0x14 winner  "<entityId>|<displayName>"       owner → all
/// </summary>
public class TagGame : MiniGameBase
{
    public const string GameId = "tag";
    public override string Id          => GameId;
    public override string DisplayName => "🏃 Tag";
    public override byte   IdByte      => 0x10;

    const byte OpHello   = 0x10;
    const byte OpPos     = 0x11;
    const byte OpIt      = 0x12;
    const byte OpScore   = 0x13;
    const byte OpWinner  = 0x14;
    const byte OpRespawn = 0x15;   // owner → all: "<entityId>|<x>|<y>"

    const float DotSize         = 36f;
    const float MoveSpeed       = 0.45f;   // arena widths per second
    const float PosBroadcastHz  = 10f;
    const float ScoreTickSec    = 3f;
    const int   PointsToWin     = 10;
    const float TagRadiusPx     = 30f;

    class PlayerView
    {
        public string EntityId;
        public string DisplayName;
        public Vector2 NormPos;       // [0..1] in arena
        public int Score;
        public bool IsIt;
        public float SurvivalTimer;   // owner-only: counts up while not-it; resets on tag
        public float IgnorePosUntil;  // owner-only: ignore inbound pos updates from this player until this time
        public Image Image;
        public Text NameLabel;
    }

    readonly Dictionary<string, PlayerView> _players = new();
    GameObject _arenaContent;
    Text _scoreboard;
    Text _winnerOverlay;
    bool _gameOver;
    bool _awarded;
    string _winnerEntityId;
    float _posTimer;
    float _tagCooldown;

    protected override void OnGameStart()
    {
        BuildArenaUI();
        AddOrUpdateLocalPlayer();
        _gameOver = false;
        _awarded  = false;
        _winnerEntityId = null;

        // Announce ourselves
        SendText(OpHello, DisplayNameOrId());

        // Owner picks initial "it" = themself if alone, else random of joined
        if (IsOwner)
        {
            // Defer initial "it" assignment 1 second so peers' hellos arrive first.
            Invoke(nameof(OwnerAssignInitialIt), 1.0f);
        }
    }

    protected override void OnGameStop()
    {
        if (IsInvoking(nameof(OwnerAssignInitialIt))) CancelInvoke(nameof(OwnerAssignInitialIt));
        if (_arenaContent != null) Destroy(_arenaContent);
        _players.Clear();
    }

    void Update()
    {
        if (_arenaContent == null) return;

        // Local input
        if (!_gameOver) HandleLocalInput();

        // Broadcast our position at PosBroadcastHz
        _posTimer += Time.deltaTime;
        if (_posTimer >= 1f / PosBroadcastHz)
        {
            _posTimer = 0;
            if (_players.TryGetValue(AuthService.EntityId, out var me))
            {
                SendText(OpPos, $"{me.NormPos.x:F3}|{me.NormPos.y:F3}");
            }
        }

        // Render dots from current state
        foreach (var p in _players.Values) RenderPlayer(p);

        // Owner-only logic
        if (IsOwner && !_gameOver)
        {
            if (_tagCooldown > 0f) _tagCooldown -= Time.deltaTime;
            else                   OwnerCheckTags();
            OwnerTickSurvival(Time.deltaTime);
        }

        UpdateScoreboard();
    }

    public override void OnGameMessage(string fromEntityId, byte[] payload)
    {
        if (payload == null || payload.Length < 1) return;
        byte op = payload[0];
        string text = payload.Length > 1
            ? System.Text.Encoding.UTF8.GetString(payload, 1, payload.Length - 1) : "";

        switch (op)
        {
            case OpHello:
                EnsurePlayer(fromEntityId, text);
                // If we're the owner and we already have an "it", re-broadcast it so the new player sees it
                if (IsOwner)
                {
                    foreach (var p in _players.Values)
                    {
                        if (p.IsIt) SendText(OpIt, p.EntityId);
                        if (p.Score > 0) SendText(OpScore, $"{p.EntityId}|{p.Score}");
                    }
                }
                break;

            case OpPos:
                if (string.IsNullOrEmpty(fromEntityId)) return;
                if (fromEntityId == AuthService.EntityId) return; // ignore echoes of our own pos
                if (!_players.TryGetValue(fromEntityId, out var pv))
                    pv = EnsurePlayer(fromEntityId, fromEntityId);
                int sep = text.IndexOf('|');
                if (sep > 0
                    && float.TryParse(text.Substring(0, sep),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var x)
                    && float.TryParse(text.Substring(sep + 1),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var y))
                {
                    // Owner: drop in-flight pos updates from a freshly-respawned
                    // player so our authoritative respawn position holds.
                    if (IsOwner && Time.time < pv.IgnorePosUntil) break;
                    pv.NormPos = new Vector2(Mathf.Clamp01(x), Mathf.Clamp01(y));
                }
                break;

            case OpIt:
                {
                    string newItId = text;
                    foreach (var p in _players.Values)
                    {
                        bool wasIt = p.IsIt;
                        p.IsIt = (p.EntityId == newItId);
                        if (wasIt != p.IsIt)
                            Debug.Log($"[Tag] 🎨 IsIt change: {p.DisplayName} → {(p.IsIt ? "IT" : "not it")} (via OpIt from {fromEntityId})");
                    }
                }
                break;

            case OpScore:
                int s2 = text.IndexOf('|');
                if (s2 > 0 && int.TryParse(text.Substring(s2 + 1), out var n))
                {
                    var entityId = text.Substring(0, s2);
                    if (!_players.TryGetValue(entityId, out var sp))
                        sp = EnsurePlayer(entityId, entityId);
                    sp.Score = n;
                }
                break;

            case OpWinner:
                int s3 = text.IndexOf('|');
                _winnerEntityId = s3 > 0 ? text.Substring(0, s3) : text;
                string winnerName = s3 > 0 ? text.Substring(s3 + 1) : _winnerEntityId;
                ShowWinner(winnerName);
                _gameOver = true;
                AwardLeaderboard(_winnerEntityId);
                break;

            case OpRespawn:
                {
                    var parts = text.Split('|');
                    if (parts.Length == 3
                        && float.TryParse(parts[1],
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var rx)
                        && float.TryParse(parts[2],
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var ry))
                    {
                        string targetId = parts[0];
                        if (_players.TryGetValue(targetId, out var target))
                        {
                            target.NormPos = new Vector2(Mathf.Clamp01(rx), Mathf.Clamp01(ry));
                            Debug.Log($"[Tag] 🌀 Respawn applied: {target.DisplayName} → ({rx:F2}, {ry:F2})");
                        }
                    }
                }
                break;
        }
    }

    // ── Owner logic ────────────────────────────────────────────────────

    void OwnerAssignInitialIt()
    {
        if (!IsOwner) return;
        if (_players.Count == 0) return;
        // Pick a random current player (including self) to be "it".
        var ids = new List<string>(_players.Keys);
        string itId = ids[Random.Range(0, ids.Count)];
        foreach (var p in _players.Values) p.IsIt = (p.EntityId == itId);
        SendText(OpIt, itId);
        Debug.Log($"[Tag] 🔴 Initial 'it' = {itId}");
    }

    void OwnerCheckTags()
    {
        PlayerView it = null;
        foreach (var p in _players.Values) if (p.IsIt) { it = p; break; }
        if (it == null) return;

        // Convert positions to pixels using arena rect size
        var size = ArenaRect.rect.size;
        Vector2 itPx = new Vector2(it.NormPos.x * size.x, it.NormPos.y * size.y);

        foreach (var p in _players.Values)
        {
            if (p == it) continue;
            Vector2 px = new Vector2(p.NormPos.x * size.x, p.NormPos.y * size.y);
            if (Vector2.Distance(itPx, px) < TagRadiusPx)
            {
                // Tag transfer + bonus to the tagger (the player who WAS it).
                const int TagBonus = 1;
                it.Score += TagBonus;
                SendText(OpScore, $"{it.EntityId}|{it.Score}");
                Debug.Log($"[Tag] 🎯 TAGGER {it.DisplayName} +{TagBonus} (now {it.Score}) — caught {p.DisplayName}");

                it.IsIt = false;
                p.IsIt = true;
                Debug.Log($"[Tag] 🎨 IsIt change (owner local): {it.DisplayName} → not it, {p.DisplayName} → IT");
                // Reset survival timers: the new "it" loses any progress, the
                // ex-"it" starts fresh on their survival run.
                p.SurvivalTimer  = 0f;
                it.SurvivalTimer = 0f;
                SendText(OpIt, p.EntityId);

                // Respawn the newly-tagged player far from the tagger so the
                // tagger can't immediately re-tag them.
                Vector2 respawn = PickRespawnFarFrom(it.NormPos);
                p.NormPos = respawn;
                // Until the tagged player's client receives the respawn and
                // starts broadcasting from the new position, ignore their old
                // in-flight pos updates so our authoritative respawn sticks.
                p.IgnorePosUntil = Time.time + 1.5f;
                SendText(OpRespawn,
                    $"{p.EntityId}|" +
                    $"{respawn.x.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}|" +
                    $"{respawn.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}");

                _tagCooldown = 1.5f; // give players time to separate before another tag can trigger

                // Bonus may have crossed the win threshold.
                if (it.Score >= PointsToWin)
                {
                    OwnerDeclareWinner(it);
                }
                break;
            }
        }
    }

    Vector2 PickRespawnFarFrom(Vector2 from)
    {
        // Reflect through center, then nudge by a small random offset and
        // clamp inside the arena with a margin.
        const float Margin = 0.1f;
        Vector2 reflected = new Vector2(1f - from.x, 1f - from.y);
        Vector2 jittered  = reflected + new Vector2(Random.Range(-0.05f, 0.05f), Random.Range(-0.05f, 0.05f));
        return new Vector2(
            Mathf.Clamp(jittered.x, Margin, 1f - Margin),
            Mathf.Clamp(jittered.y, Margin, 1f - Margin));
    }

    void OwnerTickSurvival(float dt)
    {
        foreach (var p in _players.Values)
        {
            if (p.IsIt)
            {
                // "It" players don't accumulate; keep their timer at 0 so they
                // start a fresh 3-second run the moment they shed the tag.
                p.SurvivalTimer = 0f;
                continue;
            }

            p.SurvivalTimer += dt;
            if (p.SurvivalTimer >= ScoreTickSec)
            {
                p.SurvivalTimer -= ScoreTickSec;
                p.Score++;
                SendText(OpScore, $"{p.EntityId}|{p.Score}");
                Debug.Log($"[Tag] 🛡 SURVIVOR {p.DisplayName} +1 (now {p.Score}) — surviving as non-it");
                if (p.Score >= PointsToWin)
                {
                    OwnerDeclareWinner(p);
                    return;
                }
            }
        }
    }

    void OwnerDeclareWinner(PlayerView p)
    {
        _winnerEntityId = p.EntityId;
        SendText(OpWinner, $"{p.EntityId}|{p.DisplayName}");
        ShowWinner(p.DisplayName);
        _gameOver = true;
        AwardLeaderboard(p.EntityId);
    }

    void AwardLeaderboard(string winnerEntityId)
    {
        if (_awarded) return;
        _awarded = true;
        var lb = GameManager.Instance != null ? GameManager.Instance.GetComponent<LeaderboardService>() : null;
        bool iWon = !string.IsNullOrEmpty(winnerEntityId) &&
                    winnerEntityId == AuthService.EntityId;
        Debug.Log($"[Tag] Game over. winner='{winnerEntityId}' me='{AuthService.EntityId}' iWon={iWon} lb={(lb!=null)}");
        if (lb == null) return;
        if (iWon) lb.SubmitScore(1);
        lb.RefreshSoon();
    }

    // ── Local input + state ────────────────────────────────────────────

    void HandleLocalInput()
    {
        if (!_players.TryGetValue(AuthService.EntityId, out var me)) return;

        Vector2 v = Vector2.zero;
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow))    v.y += 1;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow))  v.y -= 1;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow))  v.x -= 1;
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) v.x += 1;
        if (v.sqrMagnitude > 0)
        {
            v = v.normalized * MoveSpeed * Time.deltaTime;
            me.NormPos = ClampInsideArena(new Vector2(
                me.NormPos.x + v.x,
                me.NormPos.y + v.y));
        }
    }

    // Clamp a normalized position so the entire DotSize square stays inside
    // the arena (rather than only the center). Falls back to plain Clamp01
    // before ArenaRect has a known size.
    Vector2 ClampInsideArena(Vector2 norm)
    {
        var size = ArenaRect != null ? ArenaRect.rect.size : Vector2.zero;
        if (size.x <= 0 || size.y <= 0)
            return new Vector2(Mathf.Clamp01(norm.x), Mathf.Clamp01(norm.y));
        float halfX = (DotSize * 0.5f) / size.x;
        float halfY = (DotSize * 0.5f) / size.y;
        return new Vector2(
            Mathf.Clamp(norm.x, halfX, 1f - halfX),
            Mathf.Clamp(norm.y, halfY, 1f - halfY));
    }

    void AddOrUpdateLocalPlayer()
    {
        var me = EnsurePlayer(AuthService.EntityId, DisplayNameOrId());
        // Spawn at a random position with a margin from the edges so two
        // players don't start stacked on top of each other at the center.
        me.NormPos = new Vector2(
            Random.Range(0.15f, 0.85f),
            Random.Range(0.15f, 0.85f));
    }

    PlayerView EnsurePlayer(string entityId, string display)
    {
        if (string.IsNullOrEmpty(entityId)) return null;

        // Fall back to the Party-level WHO cache when the caller didn't
        // pass a name (e.g. we got a `pos` message before the `hello`).
        if (string.IsNullOrEmpty(display) || display == entityId)
        {
            var cached = PartyService.ResolveName(entityId);
            if (!string.IsNullOrEmpty(cached) && cached != entityId) display = cached;
        }

        if (_players.TryGetValue(entityId, out var existing))
        {
            if (!string.IsNullOrEmpty(display) && display != entityId)
            {
                existing.DisplayName = display;
                if (existing.NameLabel != null) existing.NameLabel.text = display;
            }
            return existing;
        }
        var pv = new PlayerView
        {
            EntityId = entityId,
            DisplayName = string.IsNullOrEmpty(display) ? entityId : display,
            NormPos = new Vector2(0.5f, 0.5f),
        };
        BuildPlayerDot(pv);
        _players[entityId] = pv;
        return pv;
    }

    string DisplayNameOrId() =>
        !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
            ? DisplayNameService.CurrentDisplayName
            : AuthService.CustomId;

    // ── UI construction ────────────────────────────────────────────────

    void BuildArenaUI()
    {
        _arenaContent = new GameObject("TagArena", typeof(RectTransform));
        var rt = _arenaContent.GetComponent<RectTransform>();
        rt.SetParent(ArenaRect, false);
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;

        _scoreboard = MakeText(_arenaContent.transform, "Scoreboard", "",
            14, TextAnchor.UpperLeft);
        var sbRT = _scoreboard.rectTransform;
        sbRT.anchorMin = new Vector2(0, 1);
        sbRT.anchorMax = new Vector2(1, 1);
        sbRT.pivot = new Vector2(0.5f, 1);
        sbRT.anchoredPosition = new Vector2(0, -8);
        sbRT.sizeDelta = new Vector2(-16, 60);
        _scoreboard.supportRichText = true;

        _winnerOverlay = MakeText(_arenaContent.transform, "WinnerOverlay", "",
            36, TextAnchor.MiddleCenter);
        var wo = _winnerOverlay.rectTransform;
        wo.anchorMin = Vector2.zero;
        wo.anchorMax = Vector2.one;
        wo.offsetMin = Vector2.zero;
        wo.offsetMax = Vector2.zero;
        _winnerOverlay.supportRichText = true;
        _winnerOverlay.color = new Color(1f, 0.85f, 0.2f, 0.95f);
        _winnerOverlay.fontStyle = FontStyle.Bold;
        _winnerOverlay.text = "";
    }

    void BuildPlayerDot(PlayerView p)
    {
        var go = new GameObject("Player_" + p.EntityId,
            typeof(RectTransform), typeof(Image));
        go.transform.SetParent(_arenaContent.transform, false);
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot     = new Vector2(0.5f, 0.5f);
        rt.sizeDelta = new Vector2(DotSize, DotSize);
        p.Image = go.GetComponent<Image>();
        p.Image.color = new Color(0.3f, 0.6f, 1f);

        // Name label above the dot
        var labelGO = new GameObject("Label", typeof(RectTransform), typeof(Text));
        labelGO.transform.SetParent(go.transform, false);
        p.NameLabel = labelGO.GetComponent<Text>();
        p.NameLabel.text = p.DisplayName;
        p.NameLabel.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (p.NameLabel.font == null)
            p.NameLabel.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        p.NameLabel.fontSize = 11;
        p.NameLabel.alignment = TextAnchor.MiddleCenter;
        p.NameLabel.color = Color.white;
        var labRT = p.NameLabel.rectTransform;
        labRT.anchorMin = new Vector2(0.5f, 1);
        labRT.anchorMax = new Vector2(0.5f, 1);
        labRT.pivot     = new Vector2(0.5f, 0);
        labRT.anchoredPosition = new Vector2(0, 4);
        labRT.sizeDelta = new Vector2(120, 16);
        p.NameLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
    }

    void RenderPlayer(PlayerView p)
    {
        if (p.Image == null) return;
        var size = ArenaRect.rect.size;
        var rt = p.Image.rectTransform;
        var clamped = ClampInsideArena(p.NormPos);
        rt.anchoredPosition = new Vector2(clamped.x * size.x, clamped.y * size.y);
        p.Image.color = p.IsIt
            ? new Color(1f, 0.3f, 0.3f)   // red
            : (p.EntityId == AuthService.EntityId
                ? new Color(0.4f, 1f, 0.5f)   // green = me
                : new Color(0.3f, 0.6f, 1f)); // blue = others
    }

    void UpdateScoreboard()
    {
        if (_scoreboard == null) return;
        var sb = new System.Text.StringBuilder();
        sb.Append("<b>TAG</b>  —  first to ").Append(PointsToWin)
          .Append("   |   ");
        sb.Append("<color=#ff8080>red</color> = it  ");
        // Hide "green = you" whenever the local player IS it (their own
        // square is red, not green) — applies to whichever client is the
        // current "it", and is restored once it transfers away.
        bool localIsIt = _players.TryGetValue(AuthService.EntityId, out var meView) && meView.IsIt;
        if (!localIsIt) sb.Append("<color=#80ff80>green</color> = you  ");
        sb.Append("<color=#80b0ff>blue</color> = others\n");
        foreach (var p in _players.Values)
        {
            string col = p.IsIt ? "#ff8080" : "#ffffff";
            sb.Append($"<color={col}>{p.DisplayName}: {p.Score}</color>   ");
        }
        _scoreboard.text = sb.ToString();
    }

    void ShowWinner(string display)
    {
        if (_winnerOverlay == null) return;
        _winnerOverlay.text = $"🏆 {display} WINS!\n(owner: click Stop Game to reset)";
    }

    // ── Helpers ───────────────────────────────────────────────────────

    void SendText(byte op, string text)
    {
        var bytes = string.IsNullOrEmpty(text)
            ? System.Array.Empty<byte>()
            : System.Text.Encoding.UTF8.GetBytes(text);
        Send(op, bytes);
    }

    static Text MakeText(Transform parent, string name, string content, int fontSize, TextAnchor anchor)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Text));
        go.transform.SetParent(parent, false);
        var t = go.GetComponent<Text>();
        t.text = content;
        t.fontSize = fontSize;
        t.alignment = anchor;
        t.color = Color.white;
        t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (t.font == null) t.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return t;
    }
}
