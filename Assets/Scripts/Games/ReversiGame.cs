using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Reversi (Othello) — turn-based 8×8 board game.
///
/// Setup: 4 starting discs in the center (white at (3,3) &amp; (4,4),
/// black at (3,4) &amp; (4,3)). Black plays first. A legal move places a disc
/// on an empty cell that flanks at least one opponent disc on a straight line
/// (horizontal, vertical, or diagonal); all flanked discs flip to the mover's
/// color. If a player has no legal moves, they pass automatically. Game ends
/// when neither player can move (or the board is full); higher disc count
/// wins.
///
/// Networking model: lobby OWNER is the referee.
///   - Owner = BLACK (plays first). First non-owner to say hello = WHITE.
///     Additional players spectate.
///   - On a player's turn, that player clicks a cell on their client which
///     sends a MOVE message to the owner.
///   - Owner validates the move, applies flips, advances the turn (auto-pass
///     if the next player has no moves), and broadcasts the new board state.
///   - All clients render the broadcast state; only the player whose turn it
///     is locally interprets clicks.
///
/// Wire-format on the GAME channel (UTF-8 strings, after id-byte+opcode):
///   0x10 hello   "&lt;displayName&gt;"
///   0x11 move    "&lt;x&gt;|&lt;y&gt;"                         current player → owner
///   0x12 state   "&lt;turnLetter&gt;|&lt;blackId&gt;|&lt;blackName&gt;|&lt;whiteId&gt;|&lt;whiteName&gt;|&lt;board64&gt;|&lt;over0/1&gt;|&lt;winnerId&gt;"
///                board64: 64 chars of '.', 'B', 'W' read left-to-right, bottom-to-top.
///                When over=1 and winnerId is empty → tie.
/// </summary>
public class ReversiGame : MiniGameBase
{
    public const string GameId = "reversi";
    public override string Id          => GameId;
    public override string DisplayName => "⚫ Reversi";
    public override byte   IdByte      => 0x40;

    const byte OpHello = 0x10;
    const byte OpMove  = 0x11;
    const byte OpState = 0x12;

    const int N = 8;
    const char Empty = '.';
    const char Black = 'B';
    const char White = 'W';

    // ── Game state (mirrored on every client) ────────────────────────
    char[,] _board;             // [x,y]; y=0 is bottom row
    char    _turn = Black;      // whose turn it is
    bool    _gameOver;
    string  _winnerEntityId = "";
    bool    _awarded;

    string _blackId, _blackName;
    string _whiteId, _whiteName;

    // ── UI ───────────────────────────────────────────────────────────
    GameObject _arenaContent;
    GameObject _gridParent;
    Image      _frameImage;
    Image[,]   _cellImages;     // background highlight per cell
    Image[,]   _discImages;     // the disc graphic per cell
    Text       _scoreboard;
    Text       _hud;
    Text       _winnerOverlay;

    bool _seatsAssigned;

    static readonly Color BlackDisc      = new Color(0.05f, 0.05f, 0.05f);
    static readonly Color WhiteDisc      = new Color(0.95f, 0.95f, 0.95f);
    static readonly Color BoardCell      = new Color(0.10f, 0.45f, 0.20f);
    static readonly Color BoardCellAlt   = new Color(0.08f, 0.40f, 0.18f);
    static readonly Color LegalHighlight = new Color(1f, 0.85f, 0.35f, 0.55f);

    // 8 directions
    static readonly Vector2Int[] Dirs = new Vector2Int[]
    {
        new(-1,-1), new(0,-1), new(1,-1),
        new(-1, 0),            new(1, 0),
        new(-1, 1), new(0, 1), new(1, 1),
    };

    protected override void OnGameStart()
    {
        BuildArenaUI();

        // Owner = Black. Seat the owner immediately; white waits for hello.
        if (IsOwner)
        {
            _blackId   = AuthService.EntityId;
            _blackName = DisplayNameOrId();
            _whiteId   = "";
            _whiteName = "";
            ResetBoard();
            BroadcastState();
            UpdateHud("Waiting for opponent…");
        }
        else
        {
            UpdateHud("Connecting to game…");
        }

        SendText(OpHello, DisplayNameOrId());
        UpdateScoreboard();
        RenderBoard();
    }

    protected override void OnGameStop()
    {
        if (_arenaContent != null) Destroy(_arenaContent);
        _arenaContent = null;
        _board        = null;
        _gameOver     = false;
        _seatsAssigned = false;
    }

    void Update()
    {
        if (_arenaContent == null || _gameOver) return;

        if (Input.GetMouseButtonDown(0) && IsMyTurn())
        {
            if (TryGetClickedCell(out var cell))
            {
                if (IsValidMove(_board, _turn, cell.x, cell.y))
                {
                    if (IsOwner) ApplyMoveOnOwner(_turn, cell.x, cell.y);
                    else         SendText(OpMove, $"{cell.x}|{cell.y}");
                }
            }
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
                if (IsOwner)
                {
                    if (string.IsNullOrEmpty(fromEntityId)) return;
                    if (fromEntityId == AuthService.EntityId) return; // own hello
                    if (string.IsNullOrEmpty(_whiteId))
                    {
                        _whiteId   = fromEntityId;
                        _whiteName = !string.IsNullOrEmpty(text) ? text : PartyService.ResolveName(fromEntityId);
                        Debug.Log($"[Reversi] White seat → {_whiteName} ({_whiteId})");
                        UpdateHud(""); // turn line takes over
                        BroadcastState();
                    }
                    else if (_whiteId == fromEntityId && !string.IsNullOrEmpty(text))
                    {
                        // refresh name
                        _whiteName = text;
                        BroadcastState();
                    }
                }
                break;

            case OpMove:
                if (IsOwner)
                {
                    var parts = text.Split('|');
                    if (parts.Length != 2) return;
                    if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                    if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)) return;

                    // Whose turn is it, and does the sender match?
                    string expected = _turn == Black ? _blackId : _whiteId;
                    if (fromEntityId != expected)
                    {
                        Debug.LogWarning($"[Reversi] Ignoring move from {fromEntityId}; not their turn.");
                        return;
                    }
                    if (!IsValidMove(_board, _turn, x, y))
                    {
                        Debug.LogWarning($"[Reversi] Illegal move {x},{y} by {fromEntityId}.");
                        return;
                    }
                    ApplyMoveOnOwner(_turn, x, y);
                }
                break;

            case OpState:
                if (!IsOwner) ApplyStateFromText(text);
                break;
        }
    }

    // ── Owner-only logic ─────────────────────────────────────────────

    void ResetBoard()
    {
        _board = new char[N, N];
        for (int x = 0; x < N; x++)
            for (int y = 0; y < N; y++)
                _board[x, y] = Empty;
        _board[3, 3] = White;
        _board[4, 4] = White;
        _board[3, 4] = Black;
        _board[4, 3] = Black;
        _turn          = Black;
        _gameOver      = false;
        _winnerEntityId = "";
        _awarded       = false;
    }

    void ApplyMoveOnOwner(char who, int x, int y)
    {
        ApplyMoveTo(_board, who, x, y);
        AdvanceTurn();
        BroadcastState();
        if (_gameOver) AwardLeaderboardIfWinner();
    }

    void AdvanceTurn()
    {
        // Try the other player; if no legal moves, try the current; if still no moves, game over.
        char other = (_turn == Black) ? White : Black;
        if (HasAnyMove(_board, other))
        {
            _turn = other;
            return;
        }
        if (HasAnyMove(_board, _turn))
        {
            // Other player passes; same color plays again.
            return;
        }
        // Neither can move → game over.
        _gameOver = true;
        int b = CountColor(_board, Black);
        int w = CountColor(_board, White);
        if      (b > w) _winnerEntityId = _blackId;
        else if (w > b) _winnerEntityId = _whiteId;
        else            _winnerEntityId = "";
    }

    void AwardLeaderboardIfWinner()
    {
        if (_awarded) return;
        if (!_gameOver) return;
        _awarded = true;
        var lb = GameManager.Instance != null ? GameManager.Instance.GetComponent<LeaderboardService>() : null;
        bool iWon = !string.IsNullOrEmpty(_winnerEntityId) &&
                    _winnerEntityId == AuthService.EntityId;
        Debug.Log($"[Reversi] Game over. winner='{_winnerEntityId}' me='{AuthService.EntityId}' iWon={iWon} lb={(lb!=null)}");
        if (lb == null) return;
        if (iWon) lb.SubmitScore(1);
        lb.RefreshSoon();
    }

    // ── Board logic (pure, used by owner; clients use IsValidMove for highlights) ─

    static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < N && y < N;

    static bool IsValidMove(char[,] board, char who, int x, int y)
    {
        if (board == null) return false;
        if (!InBounds(x, y)) return false;
        if (board[x, y] != Empty) return false;
        char other = (who == Black) ? White : Black;
        foreach (var d in Dirs)
        {
            int cx = x + d.x, cy = y + d.y;
            if (!InBounds(cx, cy) || board[cx, cy] != other) continue;
            cx += d.x; cy += d.y;
            while (InBounds(cx, cy))
            {
                if (board[cx, cy] == Empty) break;
                if (board[cx, cy] == who)   return true;
                cx += d.x; cy += d.y;
            }
        }
        return false;
    }

    static void ApplyMoveTo(char[,] board, char who, int x, int y)
    {
        if (!IsValidMove(board, who, x, y)) return;
        char other = (who == Black) ? White : Black;
        board[x, y] = who;
        foreach (var d in Dirs)
        {
            int cx = x + d.x, cy = y + d.y;
            var toFlip = new List<Vector2Int>();
            while (InBounds(cx, cy) && board[cx, cy] == other)
            {
                toFlip.Add(new Vector2Int(cx, cy));
                cx += d.x; cy += d.y;
            }
            if (InBounds(cx, cy) && board[cx, cy] == who)
            {
                foreach (var p in toFlip) board[p.x, p.y] = who;
            }
        }
    }

    static bool HasAnyMove(char[,] board, char who)
    {
        for (int x = 0; x < N; x++)
            for (int y = 0; y < N; y++)
                if (IsValidMove(board, who, x, y)) return true;
        return false;
    }

    static int CountColor(char[,] board, char who)
    {
        int n = 0;
        for (int x = 0; x < N; x++)
            for (int y = 0; y < N; y++)
                if (board[x, y] == who) n++;
        return n;
    }

    // ── State serialization ──────────────────────────────────────────

    void BroadcastState()
    {
        var sb = new System.Text.StringBuilder(80);
        sb.Append(_turn).Append('|')
          .Append(_blackId ?? "").Append('|').Append(SafeName(_blackName)).Append('|')
          .Append(_whiteId ?? "").Append('|').Append(SafeName(_whiteName)).Append('|');
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
                sb.Append(_board != null ? _board[x, y] : Empty);
        sb.Append('|').Append(_gameOver ? '1' : '0').Append('|').Append(_winnerEntityId ?? "");
        SendText(OpState, sb.ToString());
    }

    static string SafeName(string s) => string.IsNullOrEmpty(s) ? "" : s.Replace('|', '_');

    void ApplyStateFromText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var f = text.Split('|');
        if (f.Length < 8) return;
        _turn      = f[0].Length > 0 ? f[0][0] : Black;
        _blackId   = f[1];
        _blackName = f[2];
        _whiteId   = f[3];
        _whiteName = f[4];
        var b64    = f[5];
        if (b64 == null || b64.Length < N * N) return;
        if (_board == null) _board = new char[N, N];
        int i = 0;
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
                _board[x, y] = b64[i++];
        _gameOver       = f[6] == "1";
        _winnerEntityId = f[7];
        _seatsAssigned  = !string.IsNullOrEmpty(_blackId) && !string.IsNullOrEmpty(_whiteId);

        UpdateScoreboard();
        RenderBoard();
        if (_gameOver)
        {
            ShowEndOverlay();
            AwardLeaderboardIfWinner();
        }
    }

    // ── Local helpers ────────────────────────────────────────────────

    bool IsMyTurn()
    {
        if (_gameOver) return false;
        if (_board == null) return false;
        string seatId = _turn == Black ? _blackId : _whiteId;
        return seatId == AuthService.EntityId;
    }

    bool TryGetClickedCell(out Vector2Int cell)
    {
        cell = default;
        if (_gridParent == null) return false;
        var rt = _gridParent.GetComponent<RectTransform>();

        Camera cam = null;
        var canvas = rt.GetComponentInParent<Canvas>();
        if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
            cam = canvas.worldCamera;

        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, Input.mousePosition, cam, out var local))
            return false;

        float cellSize = ComputeCellSize();
        if (cellSize <= 0f) return false;
        float halfBoard = (N * cellSize) * 0.5f;

        // local is in grid-parent coords with origin at center; convert to bottom-left.
        float bx = local.x + halfBoard;
        float by = local.y + halfBoard;
        int   cx = Mathf.FloorToInt(bx / cellSize);
        int   cy = Mathf.FloorToInt(by / cellSize);
        if (cx < 0 || cy < 0 || cx >= N || cy >= N) return false;
        cell = new Vector2Int(cx, cy);
        return true;
    }

    string DisplayNameOrId() =>
        !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
            ? DisplayNameService.CurrentDisplayName
            : AuthService.CustomId;

    // ── UI ───────────────────────────────────────────────────────────

    void BuildArenaUI()
    {
        _arenaContent = new GameObject("ReversiArena", typeof(RectTransform));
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

        _hud = MakeText(_arenaContent.transform, "Hud", "",
            12, TextAnchor.LowerCenter);
        var hudRT = _hud.rectTransform;
        hudRT.anchorMin = new Vector2(0, 0);
        hudRT.anchorMax = new Vector2(1, 0);
        hudRT.pivot = new Vector2(0.5f, 0);
        hudRT.anchoredPosition = new Vector2(0, 6);
        hudRT.sizeDelta = new Vector2(-16, 22);
        _hud.color = new Color(1f, 1f, 1f, 0.8f);

        _gridParent = new GameObject("Board", typeof(RectTransform));
        var gpRT = _gridParent.GetComponent<RectTransform>();
        gpRT.SetParent(_arenaContent.transform, false);
        gpRT.anchorMin = new Vector2(0.5f, 0.5f);
        gpRT.anchorMax = new Vector2(0.5f, 0.5f);
        gpRT.pivot     = new Vector2(0.5f, 0.5f);

        // Frame
        var frameGO = new GameObject("Frame", typeof(RectTransform), typeof(Image));
        frameGO.transform.SetParent(_gridParent.transform, false);
        var frRT = frameGO.GetComponent<RectTransform>();
        frRT.anchorMin = new Vector2(0.5f, 0.5f);
        frRT.anchorMax = new Vector2(0.5f, 0.5f);
        frRT.pivot     = new Vector2(0.5f, 0.5f);
        frRT.anchoredPosition = Vector2.zero;
        _frameImage = frameGO.GetComponent<Image>();
        _frameImage.color = new Color(0f, 0f, 0f, 0.7f);
        _frameImage.raycastTarget = false;

        // Cells + discs (we create a grid of 64 cells regardless of size)
        _cellImages = new Image[N, N];
        _discImages = new Image[N, N];
        for (int y = 0; y < N; y++)
        {
            for (int x = 0; x < N; x++)
            {
                var cellGO = new GameObject($"Cell_{x}_{y}", typeof(RectTransform), typeof(Image));
                cellGO.transform.SetParent(_gridParent.transform, false);
                var cRT = cellGO.GetComponent<RectTransform>();
                cRT.anchorMin = new Vector2(0.5f, 0.5f);
                cRT.anchorMax = new Vector2(0.5f, 0.5f);
                cRT.pivot     = new Vector2(0.5f, 0.5f);
                var cImg = cellGO.GetComponent<Image>();
                cImg.color = ((x + y) % 2 == 0) ? BoardCell : BoardCellAlt;
                cImg.raycastTarget = false;
                _cellImages[x, y] = cImg;

                var discGO = new GameObject($"Disc_{x}_{y}", typeof(RectTransform), typeof(Image));
                discGO.transform.SetParent(cellGO.transform, false);
                var dRT = discGO.GetComponent<RectTransform>();
                dRT.anchorMin = new Vector2(0.5f, 0.5f);
                dRT.anchorMax = new Vector2(0.5f, 0.5f);
                dRT.pivot     = new Vector2(0.5f, 0.5f);
                var dImg = discGO.GetComponent<Image>();
                dImg.raycastTarget = false;
                dImg.enabled = false;
                _discImages[x, y] = dImg;
            }
        }

        _winnerOverlay = MakeText(_arenaContent.transform, "WinnerOverlay", "",
            32, TextAnchor.MiddleCenter);
        var wo = _winnerOverlay.rectTransform;
        wo.anchorMin = Vector2.zero;
        wo.anchorMax = Vector2.one;
        wo.offsetMin = Vector2.zero;
        wo.offsetMax = Vector2.zero;
        _winnerOverlay.supportRichText = true;
        _winnerOverlay.color = new Color(1f, 0.85f, 0.2f, 0.95f);
        _winnerOverlay.fontStyle = FontStyle.Bold;
    }

    float ComputeCellSize()
    {
        if (ArenaRect == null) return 0f;
        var size = ArenaRect.rect.size;
        // Reserve ~80px vertical for scoreboard + HUD.
        float availW = Mathf.Max(size.x - 16f, 1f);
        float availH = Mathf.Max(size.y - 80f, 1f);
        return Mathf.Floor(Mathf.Min(availW / N, availH / N));
    }

    void RenderBoard()
    {
        if (_cellImages == null || _board == null) return;
        float cell = ComputeCellSize();
        if (cell <= 0f) return;

        if (_frameImage != null)
            _frameImage.rectTransform.sizeDelta = new Vector2(N * cell + 4, N * cell + 4);

        float halfBoard = (N * cell) * 0.5f;
        bool myTurn   = IsMyTurn();
        char myColor  = (AuthService.EntityId == _blackId) ? Black
                       : (AuthService.EntityId == _whiteId) ? White : Empty;

        for (int y = 0; y < N; y++)
        {
            for (int x = 0; x < N; x++)
            {
                var cImg = _cellImages[x, y];
                var dImg = _discImages[x, y];

                cImg.rectTransform.sizeDelta = new Vector2(cell - 2, cell - 2);
                cImg.rectTransform.anchoredPosition = new Vector2(
                    -halfBoard + cell * 0.5f + x * cell,
                    -halfBoard + cell * 0.5f + y * cell);

                // Base color
                Color baseCol = ((x + y) % 2 == 0) ? BoardCell : BoardCellAlt;

                // Highlight legal moves for ME on MY turn
                if (myTurn && myColor != Empty && _board[x, y] == Empty
                    && IsValidMove(_board, _turn, x, y))
                {
                    baseCol = Color.Lerp(baseCol, LegalHighlight, 0.65f);
                }
                cImg.color = baseCol;

                // Disc
                char p = _board[x, y];
                if (p == Empty)
                {
                    dImg.enabled = false;
                }
                else
                {
                    dImg.enabled = true;
                    dImg.color   = (p == Black) ? BlackDisc : WhiteDisc;
                    dImg.rectTransform.sizeDelta = new Vector2(cell * 0.78f, cell * 0.78f);
                }
            }
        }
    }

    void UpdateScoreboard()
    {
        if (_scoreboard == null) return;
        int b = (_board != null) ? CountColor(_board, Black) : 2;
        int w = (_board != null) ? CountColor(_board, White) : 2;
        string blackName = string.IsNullOrEmpty(_blackName) ? "—" : _blackName;
        string whiteName = string.IsNullOrEmpty(_whiteName) ? "(waiting…)" : _whiteName;
        string turnLabel = _gameOver
            ? "<color=#ffd060>Game over</color>"
            : (_turn == Black
                ? $"<color=#ffd060>● {blackName} to move</color>"
                : $"<color=#ffd060>○ {whiteName} to move</color>");
        _scoreboard.text =
            $"<b>REVERSI</b>   {turnLabel}\n" +
            $"<color=#cccccc>● {blackName}: {b}</color>     " +
            $"<color=#cccccc>○ {whiteName}: {w}</color>";
    }

    void UpdateHud(string msg)
    {
        if (_hud != null) _hud.text = msg;
    }

    void ShowEndOverlay()
    {
        if (_winnerOverlay == null) return;
        if (string.IsNullOrEmpty(_winnerEntityId))
        {
            _winnerOverlay.text = "TIE!\n(owner: click Stop Game to reset)";
        }
        else
        {
            string winnerName = _winnerEntityId == _blackId ? _blackName
                              : _winnerEntityId == _whiteId ? _whiteName
                              : "?";
            _winnerOverlay.text = $"🏆 {winnerName} WINS!\n(owner: click Stop Game to reset)";
        }
    }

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

    void Awake() { /* cell + disc arrays are created in BuildArenaUI */ }
    void OnDestroy() { /* nothing extra */ }

    // Re-render when scoreboard/state changes after applying state
    void LateUpdate()
    {
        if (_arenaContent == null) return;
        // Cheap to re-render every frame given only 64 images; ensures legal-move highlights track turn changes.
        RenderBoard();
        UpdateScoreboard();
        if (_gameOver) ShowEndOverlay();
    }
}
