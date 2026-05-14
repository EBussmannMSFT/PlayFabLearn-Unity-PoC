using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Two-player Pong. Owner controls the LEFT paddle, the first non-owner
/// controls the RIGHT paddle (extra players spectate).
///
/// Networking model: lobby OWNER is the referee.
///   - Each playing client streams its own paddle Y (~20 Hz).
///   - Owner simulates the ball and broadcasts ball pos+vel (~20 Hz).
///   - Owner detects scoring, awards points, declares winner.
///
/// Wire-format on the GAME channel (UTF-8 strings, after id-byte+opcode):
///   0x10 hello   "<displayName>"
///   0x11 paddle  "<yNorm>"                          any → all
///   0x12 ball    "<x>|<y>|<vx>|<vy>"                owner → all
///   0x13 score   "<leftScore>|<rightScore>"         owner → all
///   0x14 winner  "<entityId>|<displayName>"         owner → all
///   0x15 assign  "<leftEntityId>|<rightEntityId>"   owner → all
/// </summary>
public class PongGame : MiniGameBase
{
    public const string GameId = "pong";
    public override string Id          => GameId;
    public override string DisplayName => "🏓 Pong";
    public override byte   IdByte      => 0x20;

    const byte OpHello  = 0x10;
    const byte OpPaddle = 0x11;
    const byte OpBall   = 0x12;
    const byte OpScore  = 0x13;
    const byte OpWinner = 0x14;
    const byte OpAssign = 0x15;

    // Arena is normalized [0,1] x [0,1]; owner is left, opponent is right.
    const float PaddleHeightNorm = 0.18f;
    const float PaddleWidthPx    = 10f;
    const float PaddleSpeed      = 0.9f;   // arena heights / second
    const float BallSizePx       = 14f;
    const float BallStartSpeed   = 0.55f;  // arena widths / second
    const float BallSpeedup      = 1.05f;  // multiplied each paddle hit
    const float BroadcastHz      = 20f;
    const int   PointsToWin      = 5;

    class PaddleView
    {
        public string EntityId;
        public string DisplayName;
        public float YNorm = 0.5f;
        public int   Score;
        public Image Image;
    }

    PaddleView _left;     // owner
    PaddleView _right;    // first non-owner
    Vector2 _ballPos = new Vector2(0.5f, 0.5f);
    Vector2 _ballVel = Vector2.zero;
    bool _ballMoving;

    GameObject _arenaContent;
    Image _ballImage;
    Text  _scoreboard;
    Text  _winnerOverlay;

    bool _gameOver;
    bool _awarded;
    float _broadcastTimer;
    float _serveCountdown;

    protected override void OnGameStart()
    {
        BuildArenaUI();
        _gameOver = false;
        _awarded  = false;

        // Owner is always left. Right slot is filled lazily as the first
        // non-owner says hello (or, if WE are the non-owner, we fill it ourselves).
        var ownerId = LobbyService.OwnerEntityId;
        _left = new PaddleView
        {
            EntityId = ownerId,
            DisplayName = ownerId == AuthService.EntityId
                ? DisplayNameOrId()
                : PartyService.ResolveName(ownerId),
        };
        BuildPaddleVisual(_left, isLeft: true);

        if (!IsOwner)
        {
            // Claim the right paddle slot.
            _right = new PaddleView
            {
                EntityId = AuthService.EntityId,
                DisplayName = DisplayNameOrId(),
            };
            BuildPaddleVisual(_right, isLeft: false);
        }

        SendText(OpHello, DisplayNameOrId());
        UpdateScoreboard();

        if (IsOwner)
        {
            // Wait briefly for the opponent's hello before serving.
            _serveCountdown = 1.5f;
        }
    }

    protected override void OnGameStop()
    {
        if (_arenaContent != null) Destroy(_arenaContent);
        _arenaContent = null;
        _left = _right = null;
        _ballMoving = false;
    }

    void Update()
    {
        if (_arenaContent == null) return;

        HandleLocalInput();

        if (IsOwner && !_gameOver)
        {
            if (!_ballMoving)
            {
                if (_serveCountdown > 0f)
                {
                    _serveCountdown -= Time.deltaTime;
                    if (_serveCountdown <= 0f && _right != null) ServeBall(toRight: Random.value > 0.5f);
                }
            }
            else
            {
                SimulateBall(Time.deltaTime);
            }
        }

        // Render
        RenderPaddle(_left);
        RenderPaddle(_right);
        RenderBall();

        // Broadcast paddle (everyone) and ball (owner only) ~20 Hz.
        _broadcastTimer += Time.deltaTime;
        if (_broadcastTimer >= 1f / BroadcastHz)
        {
            _broadcastTimer = 0f;
            BroadcastMyPaddle();
            if (IsOwner && _ballMoving) BroadcastBall();
        }
    }

    public override void OnGameMessage(string fromEntityId, byte[] payload)
    {
        if (payload == null || payload.Length < 1) return;
        byte op = payload[0];
        string text = payload.Length > 1
            ? System.Text.Encoding.UTF8.GetString(payload, 1, payload.Length - 1)
            : "";

        switch (op)
        {
            case OpHello:
                OnHello(fromEntityId, text);
                break;

            case OpPaddle:
                {
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                        return;
                    var pv = ResolvePaddle(fromEntityId);
                    if (pv != null)
                    {
                        float halfH = PaddleHeightNorm * 0.5f;
                        pv.YNorm = Mathf.Clamp(y, halfH, 1f - halfH);
                    }
                }
                break;

            case OpBall:
                if (!IsOwner)
                {
                    var parts = text.Split('|');
                    if (parts.Length == 4
                        && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var bx)
                        && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var by)
                        && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var vx)
                        && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var vy))
                    {
                        _ballPos = new Vector2(bx, by);
                        _ballVel = new Vector2(vx, vy);
                        _ballMoving = vx != 0f || vy != 0f;
                    }
                }
                break;

            case OpScore:
                {
                    var parts = text.Split('|');
                    if (parts.Length == 2
                        && int.TryParse(parts[0], out var ls)
                        && int.TryParse(parts[1], out var rs))
                    {
                        if (_left != null)  _left.Score  = ls;
                        if (_right != null) _right.Score = rs;
                        UpdateScoreboard();
                    }
                }
                break;

            case OpWinner:
                {
                    var parts = text.Split('|');
                    string winnerId   = parts.Length > 0 ? parts[0] : "?";
                    string winnerName = parts.Length > 1 ? parts[1] : winnerId;
                    ShowWinner(winnerName);
                    _gameOver = true;
                    AwardLeaderboard(winnerId);
                }
                break;

            case OpAssign:
                {
                    var parts = text.Split('|');
                    if (parts.Length == 2)
                    {
                        // Owner is informing us of slot assignments. Make sure
                        // our local view matches (mostly relevant for late joiners).
                        EnsurePaddle(parts[0], isLeft: true);
                        EnsurePaddle(parts[1], isLeft: false);
                    }
                }
                break;
        }
    }

    // ── Owner-only logic ──────────────────────────────────────────────

    void OnHello(string fromEntityId, string display)
    {
        if (string.IsNullOrEmpty(fromEntityId)) return;

        // Cache name
        if (!string.IsNullOrEmpty(display))
        {
            if (_left  != null && _left.EntityId  == fromEntityId) { _left.DisplayName  = display; }
            if (_right != null && _right.EntityId == fromEntityId) { _right.DisplayName = display; }
        }

        if (IsOwner)
        {
            // First non-owner to say hello takes the right paddle.
            if (_right == null && fromEntityId != AuthService.EntityId)
            {
                _right = new PaddleView
                {
                    EntityId = fromEntityId,
                    DisplayName = !string.IsNullOrEmpty(display) ? display : PartyService.ResolveName(fromEntityId),
                };
                BuildPaddleVisual(_right, isLeft: false);
                SendText(OpAssign, $"{_left.EntityId}|{_right.EntityId}");
                Debug.Log($"[Pong] Right paddle assigned to {_right.DisplayName} ({_right.EntityId})");
            }
        }
        else
        {
            // Non-owner: if owner just said hello, refresh left name.
            if (_left != null && _left.EntityId == fromEntityId && !string.IsNullOrEmpty(display))
                _left.DisplayName = display;
        }

        UpdateScoreboard();
    }

    void ServeBall(bool toRight)
    {
        _ballPos = new Vector2(0.5f, 0.5f);
        float dirX = toRight ? 1f : -1f;
        float dirY = Random.Range(-0.5f, 0.5f);
        var v = new Vector2(dirX, dirY).normalized * BallStartSpeed;
        _ballVel = v;
        _ballMoving = true;
        BroadcastBall();
    }

    void SimulateBall(float dt)
    {
        if (_arenaContent == null || _left == null) return;

        _ballPos += _ballVel * dt;

        // Top/bottom bounce — clamp the ball's CENTER so its edges (half
        // ball height in normalized Y) stay inside the arena rather than
        // letting half the ball leave the play area.
        var arenaSize = ArenaRect.rect.size;
        float halfBallY = (BallSizePx * 0.5f) / Mathf.Max(arenaSize.y, 1f);
        if (_ballPos.y <= halfBallY && _ballVel.y < 0f)
        {
            _ballPos.y = halfBallY;
            _ballVel.y = -_ballVel.y;
        }
        else if (_ballPos.y >= 1f - halfBallY && _ballVel.y > 0f)
        {
            _ballPos.y = 1f - halfBallY;
            _ballVel.y = -_ballVel.y;
        }

        // Paddle collision (in normalized space)
        var size = ArenaRect.rect.size;
        float halfBallNormX = (BallSizePx * 0.5f) / size.x;
        float leftX  = (PaddleWidthPx + BallSizePx * 0.5f) / size.x;        // ball left edge ≈ paddle right edge
        float rightX = 1f - (PaddleWidthPx + BallSizePx * 0.5f) / size.x;
        float halfH  = PaddleHeightNorm * 0.5f;

        if (_ballVel.x < 0f && _ballPos.x <= leftX)
        {
            if (_left != null && Mathf.Abs(_ballPos.y - _left.YNorm) <= halfH)
            {
                _ballPos.x = leftX;
                BounceOffPaddle(_left.YNorm, +1f);
            }
            else if (_ballPos.x < -0.02f)
            {
                if (_right != null) _right.Score++;
                OnScored();
            }
        }
        else if (_ballVel.x > 0f && _ballPos.x >= rightX)
        {
            if (_right != null && Mathf.Abs(_ballPos.y - _right.YNorm) <= halfH)
            {
                _ballPos.x = rightX;
                BounceOffPaddle(_right.YNorm, -1f);
            }
            else if (_ballPos.x > 1.02f)
            {
                if (_left != null) _left.Score++;
                OnScored();
            }
        }
    }

    void BounceOffPaddle(float paddleY, float dirX)
    {
        // Reflect with extra Y based on impact offset for variety.
        float offset = (_ballPos.y - paddleY) / (PaddleHeightNorm * 0.5f);
        offset = Mathf.Clamp(offset, -1f, 1f);
        var v = new Vector2(dirX, offset * 0.9f).normalized * (_ballVel.magnitude * BallSpeedup);
        _ballVel = v;
        BroadcastBall();
    }

    void OnScored()
    {
        SendText(OpScore, $"{(_left?.Score ?? 0)}|{(_right?.Score ?? 0)}");
        UpdateScoreboard();

        PaddleView winner = null;
        if (_left != null  && _left.Score  >= PointsToWin) winner = _left;
        if (_right != null && _right.Score >= PointsToWin) winner = _right;

        if (winner != null)
        {
            SendText(OpWinner, $"{winner.EntityId}|{winner.DisplayName}");
            ShowWinner(winner.DisplayName);
            _gameOver = true;
            _ballMoving = false;
            AwardLeaderboard(winner.EntityId);
        }
        else
        {
            // Reset for next serve
            _ballMoving = false;
            _ballVel = Vector2.zero;
            _ballPos = new Vector2(0.5f, 0.5f);
            _serveCountdown = 1.0f;
            BroadcastBall(); // freeze ball at center for everyone
        }
    }

    // ── Local input ───────────────────────────────────────────────────

    void HandleLocalInput()
    {
        var me = MyPaddle();
        if (me == null) return;

        float dy = 0f;
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow))   dy += 1f;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) dy -= 1f;
        if (dy != 0f)
        {
            // YNorm is the paddle's CENTER. Clamp so the paddle's edges
            // (half height) stay inside the arena instead of only the
            // center reaching 0..1 (which let half the paddle leave the
            // play area).
            float halfH = PaddleHeightNorm * 0.5f;
            me.YNorm = Mathf.Clamp(
                me.YNorm + dy * PaddleSpeed * Time.deltaTime,
                halfH,
                1f - halfH);
        }
    }

    PaddleView MyPaddle()
    {
        if (_left  != null && _left.EntityId  == AuthService.EntityId) return _left;
        if (_right != null && _right.EntityId == AuthService.EntityId) return _right;
        return null;
    }

    PaddleView ResolvePaddle(string entityId)
    {
        if (string.IsNullOrEmpty(entityId)) return null;
        if (_left  != null && _left.EntityId  == entityId) return _left;
        if (_right != null && _right.EntityId == entityId) return _right;
        return null;
    }

    void EnsurePaddle(string entityId, bool isLeft)
    {
        if (string.IsNullOrEmpty(entityId)) return;
        if (isLeft)
        {
            if (_left == null)
            {
                _left = new PaddleView { EntityId = entityId, DisplayName = PartyService.ResolveName(entityId) };
                BuildPaddleVisual(_left, true);
            }
        }
        else
        {
            if (_right == null)
            {
                _right = new PaddleView { EntityId = entityId, DisplayName = PartyService.ResolveName(entityId) };
                BuildPaddleVisual(_right, false);
            }
        }
        UpdateScoreboard();
    }

    // ── Networking helpers ────────────────────────────────────────────

    void BroadcastMyPaddle()
    {
        var me = MyPaddle();
        if (me == null) return;
        SendText(OpPaddle, me.YNorm.ToString("F3", CultureInfo.InvariantCulture));
    }

    void BroadcastBall()
    {
        SendText(OpBall,
            $"{_ballPos.x.ToString("F3", CultureInfo.InvariantCulture)}|" +
            $"{_ballPos.y.ToString("F3", CultureInfo.InvariantCulture)}|" +
            $"{_ballVel.x.ToString("F3", CultureInfo.InvariantCulture)}|" +
            $"{_ballVel.y.ToString("F3", CultureInfo.InvariantCulture)}");
    }

    void SendText(byte op, string text)
    {
        var bytes = string.IsNullOrEmpty(text)
            ? System.Array.Empty<byte>()
            : System.Text.Encoding.UTF8.GetBytes(text);
        Send(op, bytes);
    }

    string DisplayNameOrId() =>
        !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
            ? DisplayNameService.CurrentDisplayName
            : AuthService.CustomId;

    // ── UI ────────────────────────────────────────────────────────────

    void BuildArenaUI()
    {
        _arenaContent = new GameObject("PongArena", typeof(RectTransform));
        var rt = _arenaContent.GetComponent<RectTransform>();
        rt.SetParent(ArenaRect, false);
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;

        _scoreboard = MakeText(_arenaContent.transform, "Scoreboard", "",
            14, TextAnchor.UpperCenter);
        var sb = _scoreboard.rectTransform;
        sb.anchorMin = new Vector2(0, 1);
        sb.anchorMax = new Vector2(1, 1);
        sb.pivot = new Vector2(0.5f, 1);
        sb.anchoredPosition = new Vector2(0, -8);
        sb.sizeDelta = new Vector2(-16, 60);
        _scoreboard.supportRichText = true;

        // Center net (decorative)
        var netGO = new GameObject("Net", typeof(RectTransform), typeof(Image));
        netGO.transform.SetParent(_arenaContent.transform, false);
        var netRT = netGO.GetComponent<RectTransform>();
        netRT.anchorMin = new Vector2(0.5f, 0);
        netRT.anchorMax = new Vector2(0.5f, 1);
        netRT.pivot     = new Vector2(0.5f, 0.5f);
        netRT.sizeDelta = new Vector2(2, -16);
        netGO.GetComponent<Image>().color = new Color(1, 1, 1, 0.18f);

        // Ball
        var ballGO = new GameObject("Ball", typeof(RectTransform), typeof(Image));
        ballGO.transform.SetParent(_arenaContent.transform, false);
        var ballRT = ballGO.GetComponent<RectTransform>();
        ballRT.anchorMin = new Vector2(0, 0);
        ballRT.anchorMax = new Vector2(0, 0);
        ballRT.pivot     = new Vector2(0.5f, 0.5f);
        ballRT.sizeDelta = new Vector2(BallSizePx, BallSizePx);
        _ballImage = ballGO.GetComponent<Image>();
        _ballImage.color = new Color(1f, 0.95f, 0.4f);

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
    }

    void BuildPaddleVisual(PaddleView pv, bool isLeft)
    {
        var go = new GameObject("Paddle_" + (isLeft ? "L" : "R"),
            typeof(RectTransform), typeof(Image));
        go.transform.SetParent(_arenaContent.transform, false);
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(isLeft ? 0 : 1, 0);
        rt.anchorMax = new Vector2(isLeft ? 0 : 1, 0);
        rt.pivot     = new Vector2(isLeft ? 0 : 1, 0.5f);
        rt.sizeDelta = new Vector2(PaddleWidthPx, 0); // height set in render
        pv.Image = go.GetComponent<Image>();
        pv.Image.color = pv.EntityId == AuthService.EntityId
            ? new Color(0.4f, 1f, 0.5f)   // green = me
            : new Color(0.3f, 0.6f, 1f);  // blue = opponent
    }

    void RenderPaddle(PaddleView pv)
    {
        if (pv == null || pv.Image == null) return;
        var size = ArenaRect.rect.size;
        var rt = pv.Image.rectTransform;
        float h = PaddleHeightNorm * size.y;
        rt.sizeDelta = new Vector2(PaddleWidthPx, h);
        rt.anchoredPosition = new Vector2(0, pv.YNorm * size.y);
    }

    void RenderBall()
    {
        if (_ballImage == null) return;
        var size = ArenaRect.rect.size;
        _ballImage.rectTransform.anchoredPosition =
            new Vector2(_ballPos.x * size.x, _ballPos.y * size.y);
    }

    void UpdateScoreboard()
    {
        if (_scoreboard == null) return;
        string lname = _left  != null ? _left.DisplayName  : "—";
        string rname = _right != null ? _right.DisplayName : "(waiting…)";
        int    ls    = _left  != null ? _left.Score  : 0;
        int    rs    = _right != null ? _right.Score : 0;
        _scoreboard.text =
            $"<b>PONG</b>  —  first to {PointsToWin}\n" +
            $"<color=#80b0ff>{lname}: {ls}</color>     <color=#80b0ff>{rname}: {rs}</color>";
    }

    void ShowWinner(string display)
    {
        if (_winnerOverlay == null) return;
        _winnerOverlay.text = $"🏆 {display} WINS!\n(owner: click Stop Game to reset)";
    }

    void AwardLeaderboard(string winnerEntityId)
    {
        if (_awarded) return;
        _awarded = true;
        var lb = GameManager.Instance != null ? GameManager.Instance.GetComponent<LeaderboardService>() : null;
        bool iWon = !string.IsNullOrEmpty(winnerEntityId) &&
                    winnerEntityId == AuthService.EntityId;
        Debug.Log($"[Pong] Game over. winner='{winnerEntityId}' me='{AuthService.EntityId}' iWon={iWon} lb={(lb!=null)}");
        if (lb == null) return;
        if (iWon) lb.SubmitScore(1);
        lb.RefreshSoon();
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
