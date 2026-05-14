using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

/// <summary>
/// Code-built demo UI for the PlayFab learning sample.
///
/// Layout (built at runtime, no scene editing):
///
///   ┌───────────────────────────────────────────────────────┐
///   │                  STATUS BAR (top)                     │
///   ├───────────┬───────────────────────────────────────────┤
///   │           │                                           │
///   │   LEFT    │              GAME AREA                    │
///   │   MENU    │              (placeholder)                │
///   │           │                                           │
///   │  Auth     ├───────────────────────────────────────────┤
///   │  Lobby    │                                           │
///   │  Match    │              CHAT PANEL                   │
///   │  Party    │   history (multi-line)                    │
///   │           │   ────────────────────────                │
///   │           │   [ type & press Enter ]   [ Send ]       │
///   └───────────┴───────────────────────────────────────────┘
///
/// Logs still go to the Unity Console (no in-game log panel here).
/// </summary>
[RequireComponent(typeof(LobbyService))]
public class DebugUI : MonoBehaviour
{
    // ── Static accessors so other scripts can find layout regions ──
    /// <summary>The "GAME" area RectTransform — child scripts can parent gameplay UI/objects here later.</summary>
    public static RectTransform GameAreaRect { get; private set; }

    Text       _statusText;
    InputField _chatInput;
    Text       _chatHistoryText;
    Text       _leaderboardText;
    Text       _lbRankCol;
    Text       _lbNameCol;
    Text       _lbScoreCol;
    readonly Queue<string> _chatLines = new();
    const int MaxChatLines = 50;

    LobbyService       _lobby;
    PartyService       _party;
    LeaderboardService _leaderboard;
    MatchmakingService _matchmaking;

    void Awake()
    {
        _lobby       = GetComponent<LobbyService>();
        _party       = GetComponent<PartyService>();
        _leaderboard = GetComponent<LeaderboardService>();
        _matchmaking = GetComponent<MatchmakingService>();

        EnsureEventSystem();
        BuildCanvas();

        Application.runInBackground = true;
    }

    bool _leaderboardEverLoaded;

    void OnEnable()
    {
        PartyService.OnChatReceived       += HandleChatReceived;
        GameManager.OnActiveGameChanged   += HandleActiveGameChanged;
        LobbyService.OnLobbyChanged       += TryAutoLoadLeaderboard;
        PlayFabEvents.OnLoginSucceeded    += HandleLoginForLeaderboard;
        LeaderboardService.OnLeaderboardRefreshed += RenderLeaderboard;
    }

    void OnDisable()
    {
        PartyService.OnChatReceived       -= HandleChatReceived;
        GameManager.OnActiveGameChanged   -= HandleActiveGameChanged;
        LobbyService.OnLobbyChanged       -= TryAutoLoadLeaderboard;
        PlayFabEvents.OnLoginSucceeded    -= HandleLoginForLeaderboard;
        LeaderboardService.OnLeaderboardRefreshed -= RenderLeaderboard;
    }

    void HandleLoginForLeaderboard(PlayFab.ClientModels.LoginResult _)
    {
        TryAutoLoadLeaderboard();
    }

    // Refresh the leaderboard the FIRST time any of these fires:
    // login succeeds, the local player joins/creates a lobby, or party/
    // matchmaking populate the lobby. After that, the per-game-end refresh
    // takes over.
    void TryAutoLoadLeaderboard()
    {
        if (_leaderboardEverLoaded) return;
        if (!AuthService.IsLoggedIn) return;
        _leaderboardEverLoaded = true;
        RefreshLeaderboardUI();
    }

    void HandleActiveGameChanged()
    {
        // When a game ends (ActiveGame becomes null), pull the latest scores
        // so the panel reflects this round's win. Delay a moment so the
        // winner's SubmitScore round-trip lands first.
        var gm = GameManager.Instance;
        if (gm != null && gm.ActiveGame == null)
        {
            StartCoroutine(RefreshLeaderboardAfter(1.5f));
        }
    }

    System.Collections.IEnumerator RefreshLeaderboardAfter(float seconds)
    {
        yield return new WaitForSeconds(seconds);
        RefreshLeaderboardUI();
    }

    void Update()
    {
        if (_statusText == null) return;
        _statusText.text = BuildStatus();
    }

    string BuildStatus()
    {
        string custom   = AuthService.IsLoggedIn ? AuthService.CustomId : "—";
        string display  = !string.IsNullOrEmpty(DisplayNameService.CurrentDisplayName)
                            ? DisplayNameService.CurrentDisplayName : "—";
        bool   amOwner  = !string.IsNullOrEmpty(LobbyService.OwnerEntityId)
                            && LobbyService.OwnerEntityId == AuthService.EntityId;
        string ownerStr;
        if (string.IsNullOrEmpty(LobbyService.OwnerEntityId)) ownerStr = "—";
        else if (amOwner) ownerStr = $"{display} (me)";
        else ownerStr = PartyService.ResolveName(LobbyService.OwnerEntityId);
        string partyState = (_party != null && _party.IsInNetwork)
                              ? "<color=#80ff80>connected</color>"
                              : "<color=#aaaaaa>idle</color>";

        return
            $"<b>player</b> {display} ({custom})\n" +
            $"<b>owner</b> {ownerStr}\n" +
            $"<b>party</b> {partyState}   <b>game</b> {ActiveGameLabel()}";
    }

    string ActiveGameLabel()
    {
        var gm = GameManager.Instance;
        if (gm == null || gm.ActiveGame == null) return "—";
        return gm.ActiveGameDisplay;
    }

    void StartGameSafe(string id)
    {
        var gm = GameManager.Instance;
        if (gm == null) { Debug.LogWarning("[UI] GameManager not present."); return; }
        if (!gm.AmOwner)
        {
            AppendChat("system", "Only the lobby owner can pick a game. Wait for them to start one.");
            return;
        }
        if (!gm.CanStart)
        {
            AppendChat("system", "Cannot start — Find Match first so the Party network is up.");
            return;
        }
        if (gm.ActiveGame != null)
        {
            AppendChat("system", "Stop the current game before starting another.");
            return;
        }
        gm.StartGame(id);
    }

    // ── Canvas construction ─────────────────────────────────────────────

    void BuildCanvas()
    {
        // Root canvas
        var canvasGO = new GameObject("DebugUI_Canvas",
            typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        canvasGO.transform.SetParent(transform, false);
        var canvas = canvasGO.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 100;
        var scaler = canvasGO.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1280, 720);
        scaler.matchWidthOrHeight = 0.5f;

        const float StatusH    = 70f;
        const float MenuW      = 240f;
        const float ChatH      = 220f;
        const float Padding    = 10f;

        // Status bar (top)
        var statusBar = MakePanel(canvasGO.transform, "StatusBar",
            new Vector2(0, 1), new Vector2(1, 1),
            new Vector2(0, -StatusH), new Vector2(0, 0),
            new Color(0, 0, 0, 0.55f));
        _statusText = MakeText(statusBar.transform, "Status",
            "(connecting...)", 14, TextAnchor.MiddleLeft);
        StretchTo(_statusText.rectTransform, new Vector2(12, 4), new Vector2(-12, -4));
        _statusText.supportRichText = true;

        // Left menu (full vertical, beneath status bar)
        var leftCol = MakeColumn(canvasGO.transform, "LeftCol",
            new Vector2(0, 0), new Vector2(0, 1),
            new Vector2(Padding, Padding), new Vector2(MenuW, -(StatusH + Padding)));

        AddHeader(leftCol, "AUTH");
        AddButton(leftCol, "(login is automatic)",
            () => Debug.Log("[Auth] Login already happens at scene Start. Stop+Play to re-login."));

        AddHeader(leftCol, "MATCHMAKING (auto)");
        AddButton(leftCol, "Find Match",   () => { if (_matchmaking) _matchmaking.FindMatch(); });
        AddButton(leftCol, "Cancel Ticket",() => { if (_matchmaking) _matchmaking.CancelTicket(); });

        AddHeader(leftCol, "LOBBY (manual)");
        AddButton(leftCol, "Create",        () => { if (_lobby) _lobby.CreateLobby(); });
        AddButton(leftCol, "Join",          () => { if (_lobby) _lobby.JoinLobby(); });
        AddButton(leftCol, "Refresh",       () => { if (_lobby) _lobby.FetchLobby(); });
        AddButton(leftCol, "Leave",         () => { if (_lobby) _lobby.LeaveLobby(); });

        AddHeader(leftCol, "PARTY (manual)");
        AddButton(leftCol, "Create",  () => { if (_party) _party.CreateAndAdvertise(); });
        AddButton(leftCol, "Join",    () => { if (_party) _party.JoinAdvertised(); });
        AddButton(leftCol, "Leave",   () => { if (_party) _party.LeaveNetwork(); });

        AddHeader(leftCol, "GAMES (owner picks)");
        AddButton(leftCol, "🏃 Tag",                  () => StartGameSafe(TagGame.GameId));
        AddButton(leftCol, "🏓 Pong",                  () => StartGameSafe(PongGame.GameId));
        AddButton(leftCol, "⚫ Reversi",                () => StartGameSafe(ReversiGame.GameId));
        AddButton(leftCol, "⏹ Stop Game",             () => { if (GameManager.Instance != null) GameManager.Instance.StopGame(); });

        // Game area (right of menu, above chat)
        var gameArea = MakePanel(canvasGO.transform, "GameArea",
            new Vector2(0, 0), new Vector2(1, 1),
            new Vector2(MenuW + Padding * 2, ChatH + Padding * 2),
            new Vector2(-Padding, -(StatusH + Padding)),
            new Color(0f, 0f, 0f, 1f));
        GameAreaRect = gameArea.GetComponent<RectTransform>();

        // Chat panel (left ¾ of bottom area to right of menu)
        BuildChatPanel(canvasGO.transform, MenuW, ChatH, Padding);
        // Leaderboard panel (right ¼)
        BuildLeaderboardPanel(canvasGO.transform, ChatH, Padding);
    }

    void BuildChatPanel(Transform canvasRoot, float menuW, float chatH, float padding)
    {
        // Anchor across the LEFT three-quarters of canvas (0..0.75). Left
        // edge starts after the menu; right edge stops a half-padding short
        // of the 0.75 split so the leaderboard owns the right quarter.
        var chatPanel = MakePanel(canvasRoot, "ChatPanel",
            new Vector2(0, 0), new Vector2(0.85f, 0),
            new Vector2(menuW + padding * 2, padding),
            new Vector2(-padding * 0.5f, chatH + padding),
            new Color(0f, 0f, 0f, 1f));

        // Header
        var header = MakeText(chatPanel.transform, "ChatHeader", "CHAT",
            12, TextAnchor.UpperLeft);
        var headerRT = header.rectTransform;
        headerRT.anchorMin = new Vector2(0, 1);
        headerRT.anchorMax = new Vector2(1, 1);
        headerRT.pivot     = new Vector2(0, 1);
        headerRT.anchoredPosition = new Vector2(10, -6);
        headerRT.sizeDelta = new Vector2(-20, 18);
        header.color = new Color(0.9f, 0.9f, 0.4f);
        header.fontStyle = FontStyle.Bold;

        // History (multi-line scrolling text)
        var historyBg = MakePanel(chatPanel.transform, "ChatHistoryBg",
            new Vector2(0, 0), new Vector2(1, 1),
            new Vector2(8, 44), new Vector2(-8, -28),
            new Color(0, 0, 0, 0.35f));

        _chatHistoryText = MakeText(historyBg.transform, "ChatHistory", "",
            12, TextAnchor.LowerLeft);
        StretchTo(_chatHistoryText.rectTransform, new Vector2(6, 4), new Vector2(-6, -4));
        _chatHistoryText.supportRichText = true;
        _chatHistoryText.horizontalOverflow = HorizontalWrapMode.Wrap;
        _chatHistoryText.verticalOverflow   = VerticalWrapMode.Truncate;

        // Input field (bottom-left) + Send button (bottom-right)
        var inputBg = MakePanel(chatPanel.transform, "ChatInputBg",
            new Vector2(0, 0), new Vector2(1, 0),
            new Vector2(8, 8), new Vector2(-90, 36),
            new Color(0.10f, 0.10f, 0.12f, 1f));

        var inputGO = new GameObject("ChatInput",
            typeof(RectTransform), typeof(Image), typeof(InputField));
        inputGO.transform.SetParent(inputBg.transform, false);
        StretchTo(inputGO.GetComponent<RectTransform>(), Vector2.zero, Vector2.zero);
        inputGO.GetComponent<Image>().color = new Color(0, 0, 0, 0);

        var placeholder = MakeText(inputGO.transform, "Placeholder", "Type a message and press Enter…",
            12, TextAnchor.MiddleLeft);
        StretchTo(placeholder.rectTransform, new Vector2(8, 0), new Vector2(-8, 0));
        placeholder.color = new Color(1, 1, 1, 0.35f);
        placeholder.fontStyle = FontStyle.Italic;

        var inputText = MakeText(inputGO.transform, "Text", "", 12, TextAnchor.MiddleLeft);
        StretchTo(inputText.rectTransform, new Vector2(8, 0), new Vector2(-8, 0));
        inputText.supportRichText = false;

        _chatInput = inputGO.GetComponent<InputField>();
        _chatInput.textComponent = inputText;
        _chatInput.placeholder   = placeholder;
        _chatInput.lineType      = InputField.LineType.SingleLine;
        _chatInput.characterLimit = 200;
        _chatInput.onSubmit.AddListener(_ => SendCurrentChat());

        // Send button
        var sendGO = new GameObject("SendBtn",
            typeof(RectTransform), typeof(Image), typeof(Button));
        sendGO.transform.SetParent(chatPanel.transform, false);
        var sendRT = sendGO.GetComponent<RectTransform>();
        sendRT.anchorMin = new Vector2(1, 0);
        sendRT.anchorMax = new Vector2(1, 0);
        sendRT.pivot     = new Vector2(1, 0);
        sendRT.anchoredPosition = new Vector2(-8, 8);
        sendRT.sizeDelta        = new Vector2(76, 28);
        sendGO.GetComponent<Image>().color = new Color(0.20f, 0.45f, 0.30f, 1);
        var sendBtn = sendGO.GetComponent<Button>();
        sendBtn.onClick.AddListener(SendCurrentChat);
        var sendLabel = MakeText(sendGO.transform, "Label", "Send", 12, TextAnchor.MiddleCenter);
        StretchTo(sendLabel.rectTransform, Vector2.zero, Vector2.zero);
    }

    void BuildLeaderboardPanel(Transform canvasRoot, float chatH, float padding)
    {
        // Right quarter of canvas (0.75..1) at the bottom.
        var lbPanel = MakePanel(canvasRoot, "LeaderboardPanel",
            new Vector2(0.85f, 0), new Vector2(1, 0),
            new Vector2(padding * 0.5f, padding),
            new Vector2(-padding, chatH + padding),
            new Color(0, 0, 0, 0.65f));

        var header = MakeText(lbPanel.transform, "LbHeader", "LEADERBOARD",
            12, TextAnchor.UpperLeft);
        var headerRT = header.rectTransform;
        headerRT.anchorMin = new Vector2(0, 1);
        headerRT.anchorMax = new Vector2(1, 1);
        headerRT.pivot     = new Vector2(0, 1);
        headerRT.anchoredPosition = new Vector2(10, -6);
        headerRT.sizeDelta = new Vector2(-20, 18);
        header.color = new Color(0.9f, 0.9f, 0.4f);
        header.fontStyle = FontStyle.Bold;

        // Body (entries) - table area
        var bodyBg = MakePanel(lbPanel.transform, "LbBodyBg",
            new Vector2(0, 0), new Vector2(1, 1),
            new Vector2(8, 8), new Vector2(-8, -28),
            new Color(0, 0, 0, 0.35f));

        // Column boundaries (normalized within bodyBg)
        const float rankEnd  = 0.22f;
        const float scoreStart = 0.70f;

        // --- Header row ---
        var headerRow = MakePanel(bodyBg.transform, "LbHeaderRow",
            new Vector2(0, 1), new Vector2(1, 1),
            new Vector2(4, -22), new Vector2(-4, -4),
            new Color(1f, 1f, 1f, 0.08f));

        var hRank  = MakeText(headerRow.transform, "HRank",  "Rank",   11, TextAnchor.MiddleCenter);
        var hName  = MakeText(headerRow.transform, "HName",  "Player", 11, TextAnchor.MiddleLeft);
        var hScore = MakeText(headerRow.transform, "HScore", "Score",  11, TextAnchor.MiddleRight);
        foreach (var t in new[] { hRank, hName, hScore })
        {
            t.color = new Color(0.9f, 0.9f, 0.4f);
            t.fontStyle = FontStyle.Bold;
        }
        SetColumnRect(hRank.rectTransform,  0f,          rankEnd,    4, 0, -2, 0);
        SetColumnRect(hName.rectTransform,  rankEnd,     scoreStart, 4, 0, -4, 0);
        SetColumnRect(hScore.rectTransform, scoreStart,  1f,         2, 0, -4, 0);

        // --- Divider ---
        var divider = MakePanel(bodyBg.transform, "LbDivider",
            new Vector2(0, 1), new Vector2(1, 1),
            new Vector2(4, -24), new Vector2(-4, -23),
            new Color(1f, 1f, 1f, 0.25f));

        // --- Body rows (3 column Texts, top-aligned, line-broken) ---
        _lbRankCol  = MakeText(bodyBg.transform, "LbRankCol",  "", 12, TextAnchor.UpperCenter);
        _lbNameCol  = MakeText(bodyBg.transform, "LbNameCol",  "<i>(waiting for login…)</i>", 12, TextAnchor.UpperLeft);
        _lbScoreCol = MakeText(bodyBg.transform, "LbScoreCol", "", 12, TextAnchor.UpperRight);
        foreach (var t in new[] { _lbRankCol, _lbNameCol, _lbScoreCol })
        {
            t.supportRichText = true;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow   = VerticalWrapMode.Truncate;
        }
        // Body sits below header row + divider (header height ~24px)
        SetBodyColumnRect(_lbRankCol.rectTransform,  0f,          rankEnd,    4, 4, -2, -28);
        SetBodyColumnRect(_lbNameCol.rectTransform,  rankEnd,     scoreStart, 4, 4, -4, -28);
        SetBodyColumnRect(_lbScoreCol.rectTransform, scoreStart,  1f,         2, 4, -4, -28);

        // Keep _leaderboardText reference non-null for legacy callers (point at the name column).
        _leaderboardText = _lbNameCol;
    }

    static void SetColumnRect(RectTransform rt, float xMin, float xMax,
                              float leftPad, float bottomPad, float rightPad, float topPad)
    {
        rt.anchorMin = new Vector2(xMin, 0);
        rt.anchorMax = new Vector2(xMax, 1);
        rt.pivot     = new Vector2(0.5f, 0.5f);
        rt.offsetMin = new Vector2(leftPad,  bottomPad);
        rt.offsetMax = new Vector2(rightPad, topPad);
    }

    static void SetBodyColumnRect(RectTransform rt, float xMin, float xMax,
                                  float leftPad, float bottomPad, float rightPad, float topPad)
    {
        // Anchored to bottom-left, top-right of body, but top offset is negative to leave header room.
        rt.anchorMin = new Vector2(xMin, 0);
        rt.anchorMax = new Vector2(xMax, 1);
        rt.pivot     = new Vector2(0.5f, 1f);
        rt.offsetMin = new Vector2(leftPad,  bottomPad);
        rt.offsetMax = new Vector2(rightPad, topPad);
    }

    void RefreshLeaderboardUI()
    {
        if (_leaderboard == null)
        {
            SetLeaderboardMessage("<color=#ff8080>(LeaderboardService not present)</color>");
            return;
        }
        SetLeaderboardMessage("<i>loading…</i>");
        // Result is rendered via OnLeaderboardRefreshed → RenderLeaderboard.
        _leaderboard.FetchTop();
    }

    void RenderLeaderboard(List<PlayFab.ClientModels.PlayerLeaderboardEntry> entries)
    {
        if (_lbNameCol == null) return;
        if (entries == null || entries.Count == 0)
        {
            SetLeaderboardMessage("<i>(no scores yet)</i>");
            return;
        }
        var rankSb  = new System.Text.StringBuilder();
        var nameSb  = new System.Text.StringBuilder();
        var scoreSb = new System.Text.StringBuilder();
        foreach (var e in entries)
        {
            string name = string.IsNullOrEmpty(e.DisplayName) ? e.PlayFabId : e.DisplayName;
            if (name.Length > 18) name = name.Substring(0, 17) + "…";
            rankSb.Append('#').Append(e.Position + 1).Append('\n');
            nameSb.Append(name).Append('\n');
            scoreSb.Append(e.StatValue).Append('\n');
        }
        _lbRankCol.text  = rankSb.ToString();
        _lbNameCol.text  = nameSb.ToString();
        _lbScoreCol.text = scoreSb.ToString();
    }

    void SetLeaderboardMessage(string msg)
    {
        if (_lbRankCol)  _lbRankCol.text  = "";
        if (_lbScoreCol) _lbScoreCol.text = "";
        if (_lbNameCol)  _lbNameCol.text  = msg;
    }

    void SendCurrentChat()
    {
        if (_chatInput == null) return;
        string text = _chatInput.text;
        if (string.IsNullOrWhiteSpace(text)) return;

        if (_party == null || !_party.IsInNetwork)
        {
            AppendChat("system", "(not connected — join a Party network first)");
        }
        else
        {
            _party.SendChat(text);
        }

        _chatInput.text = string.Empty;
        // Re-focus the input so the user can keep typing
        _chatInput.ActivateInputField();
    }

    void HandleChatReceived(string sender, string text)
    {
        AppendChat(sender, text);
    }

    void AppendChat(string sender, string text)
    {
        string color = sender == DisplayNameService.CurrentDisplayName ? "#80c0ff" : "#ffd070";
        if (sender == "system") color = "#aaaaaa";
        _chatLines.Enqueue($"<color={color}><b>{sender}:</b></color> {text}");
        while (_chatLines.Count > MaxChatLines) _chatLines.Dequeue();
        if (_chatHistoryText != null)
        {
            _chatHistoryText.text = string.Join("\n", _chatLines);
            Canvas.ForceUpdateCanvases();
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    static void EnsureEventSystem()
    {
#if UNITY_2023_1_OR_NEWER
        var existing = Object.FindFirstObjectByType<EventSystem>();
#else
        var existing = Object.FindObjectOfType<EventSystem>();
#endif
        if (existing == null)
        {
            new GameObject("EventSystem",
                typeof(EventSystem), typeof(StandaloneInputModule));
        }
    }

    static GameObject MakePanel(Transform parent, string name,
        Vector2 anchorMin, Vector2 anchorMax,
        Vector2 offsetMin, Vector2 offsetMax,
        Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.offsetMin = offsetMin;
        rt.offsetMax = offsetMax;
        go.GetComponent<Image>().color = color;
        return go;
    }

    static GameObject MakeColumn(Transform parent, string name,
        Vector2 anchorMin, Vector2 anchorMax,
        Vector2 offsetMin, Vector2 offsetMax)
    {
        var panel = MakePanel(parent, name, anchorMin, anchorMax, offsetMin, offsetMax,
            new Color(0, 0, 0, 0.45f));

        var layout = panel.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(8, 8, 8, 8);
        layout.spacing = 4;
        layout.childForceExpandWidth = true;
        layout.childForceExpandHeight = false;
        layout.childAlignment = TextAnchor.UpperLeft;

        var fitter = panel.AddComponent<ContentSizeFitter>();
        fitter.verticalFit = ContentSizeFitter.FitMode.Unconstrained;

        return panel;
    }

    static void AddHeader(GameObject parent, string label)
    {
        var t = MakeText(parent.transform, "Header_" + label, label, 12, TextAnchor.MiddleLeft);
        var le = t.gameObject.AddComponent<LayoutElement>();
        le.preferredHeight = 22;
        t.color = new Color(0.9f, 0.9f, 0.4f);
        t.fontStyle = FontStyle.Bold;
    }

    static void AddButton(GameObject parent, string label, System.Action onClick)
    {
        var go = new GameObject("Btn_" + label,
            typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
        go.transform.SetParent(parent.transform, false);
        go.GetComponent<Image>().color = new Color(0.18f, 0.18f, 0.22f, 0.95f);
        go.GetComponent<LayoutElement>().preferredHeight = 26;

        var btn = go.GetComponent<Button>();
        var colors = btn.colors;
        colors.highlightedColor = new Color(0.30f, 0.40f, 0.55f, 1);
        colors.pressedColor     = new Color(0.20f, 0.55f, 0.30f, 1);
        btn.colors = colors;
        btn.onClick.AddListener(() => onClick?.Invoke());

        var t = MakeText(go.transform, "Label", label, 11, TextAnchor.MiddleCenter);
        StretchTo(t.rectTransform, new Vector2(6, 0), new Vector2(-6, 0));
        t.color = Color.white;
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
        // LegacyRuntime.ttf ships with all Unity versions and works without TMP.
        t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (t.font == null)
            t.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return t;
    }

    static void StretchTo(RectTransform rt, Vector2 offsetMin, Vector2 offsetMax)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = offsetMin;
        rt.offsetMax = offsetMax;
    }
}
