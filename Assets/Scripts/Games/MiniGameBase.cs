using UnityEngine;

/// <summary>
/// Base class for all mini-games hosted inside DebugUI.GameAreaRect.
///
/// Lifecycle (driven by GameManager):
///   OnGameStart(isOwner)  — called once when the game becomes active.
///   OnGameStop()          — called once when the game is being torn down.
///   Update()              — your normal MonoBehaviour update.
///   OnGameMessage(...)    — game-channel messages routed via GameManager.
///
/// Each mini-game owns a child GameObject under DebugUI.GameAreaRect that it
/// destroys in OnGameStop().
///
/// "Owner" = the lobby/party owner. For simplicity, the owner is the
/// referee for scoring/collisions. Other clients send their inputs and
/// render whatever the owner broadcasts.
/// </summary>
public abstract class MiniGameBase : MonoBehaviour
{
    /// <summary>Stable id used in GAME|start|<id> messages.</summary>
    public abstract string Id { get; }

    /// <summary>Display label shown on the buttons / status bar.</summary>
    public abstract string DisplayName { get; }

    /// <summary>True if this client is the lobby owner.</summary>
    protected bool IsOwner { get; private set; }

    /// <summary>The RectTransform we may parent UI children under.</summary>
    protected RectTransform ArenaRect { get; private set; }

    public void Begin(RectTransform arena, bool isOwner)
    {
        ArenaRect = arena;
        IsOwner   = isOwner;
        OnGameStart();
    }

    public void End()
    {
        OnGameStop();
    }

    protected abstract void OnGameStart();
    protected abstract void OnGameStop();

    /// <summary>
    /// Called by GameManager when a game-channel message addressed to this
    /// game arrives (i.e. the message's first byte matches our Id-byte).
    /// </summary>
    public abstract void OnGameMessage(string fromEntityId, byte[] payload);

    /// <summary>
    /// Helper: send a game-message via PartyService with this game's id-byte
    /// prefixed so the right mini-game receives it.
    /// </summary>
    protected void Send(byte opcode, byte[] data = null)
    {
        var party = GameManager.Instance != null ? GameManager.Instance.Party : null;
        if (party == null) return;
        int len = 2 + (data?.Length ?? 0);
        var buf = new byte[len];
        buf[0] = IdByte;
        buf[1] = opcode;
        if (data != null && data.Length > 0)
            System.Buffer.BlockCopy(data, 0, buf, 2, data.Length);
        party.SendGameMessage(buf);
    }

    /// <summary>One byte that identifies this game in network messages.</summary>
    public abstract byte IdByte { get; }
}
