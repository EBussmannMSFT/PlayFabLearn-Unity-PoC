using System.Collections.Generic;
using PlayFab;
using PlayFab.ClientModels;
using UnityEngine;

/// <summary>
/// Tracks per-player win count and exposes it as a PlayFab statistic for
/// the leaderboard.
///
/// The PlayFab statistic ("highScore") is Max-aggregated, which means we
/// have to submit a strictly increasing absolute value each time we want the
/// number to go up. To make that work we:
///   1. Read the player's current stat value at login (so we know our true
///      total even after a fresh app launch).
///   2. Treat <see cref="SubmitScore(int)"/> as a DELTA — it adds to the
///      cached total and submits the new absolute value.
///
/// NOTE: Submitting scores from the client requires the title-side toggle
/// "Allow client to post player statistics" to be enabled. In a shipped game
/// you would instead submit the score from a trusted server (CloudScript or
/// Azure Function) after validating the match result. We'll switch to that
/// pattern in a later step.
/// </summary>
public class LeaderboardService : MonoBehaviour
{
    [SerializeField] private string statisticName = "highScore";
    [SerializeField] private int    topN          = 10;

    /// <summary>Fired after a successful SubmitScore so UIs can refresh.</summary>
    public static System.Action OnScoreSubmitted;

    /// <summary>Fired whenever a fresh top-N is fetched from PlayFab.</summary>
    public static System.Action<List<PlayerLeaderboardEntry>> OnLeaderboardRefreshed;

    int  _localTotal;       // running absolute value we last submitted (or fetched)
    bool _localTotalKnown;  // false until we've fetched our current stat

    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    void HandleLogin(LoginResult _)
    {
        // Get our current value so subsequent SubmitScore() deltas accumulate
        // correctly even on a fresh launch.
        FetchMyCurrentTotal();
        // Show the current leaderboard so the player has something to see
        // on first launch. Real scores are submitted by the mini-games on win.
        FetchTop();
    }

    void FetchMyCurrentTotal()
    {
        var req = new GetPlayerStatisticsRequest
        {
            StatisticNames = new List<string> { statisticName }
        };
        PlayFabClientAPI.GetPlayerStatistics(req,
            r =>
            {
                int v = 0;
                if (r.Statistics != null)
                {
                    foreach (var s in r.Statistics)
                        if (s.StatisticName == statisticName) { v = s.Value; break; }
                }
                _localTotal      = v;
                _localTotalKnown = true;
                Debug.Log($"[Leaderboard] My current {statisticName} = {v}");
            },
            err => Debug.LogWarning($"[Leaderboard] GetPlayerStatistics failed: {err.GenerateErrorReport()}"));
    }

    /// <summary>
    /// Adds <paramref name="delta"/> wins to the local total and submits the
    /// new absolute value. Use SubmitScore(1) for "I won one game".
    /// </summary>
    public void SubmitScore(int delta)
    {
        if (!_localTotalKnown)
        {
            // Haven't heard back from PlayFab yet. Submit the delta as a
            // floor — Max aggregation will keep the higher of the two.
            Debug.LogWarning("[Leaderboard] Local total not yet known; submitting delta as absolute floor.");
            SubmitAbsolute(Mathf.Max(delta, 1));
            return;
        }
        _localTotal += delta;
        SubmitAbsolute(_localTotal);
    }

    void SubmitAbsolute(int absolute)
    {
        Debug.Log($"[Leaderboard] Submitting {statisticName} = {absolute}");

        var request = new UpdatePlayerStatisticsRequest
        {
            Statistics = new List<StatisticUpdate>
            {
                new StatisticUpdate { StatisticName = statisticName, Value = absolute }
            }
        };

        PlayFabClientAPI.UpdatePlayerStatistics(request,
            _ =>
            {
                Debug.Log("[Leaderboard] ✅ Score submitted");
                _localTotal      = Mathf.Max(_localTotal, absolute);
                _localTotalKnown = true;
                FetchTop();
                OnScoreSubmitted?.Invoke();
            },
            err => Debug.LogError($"[Leaderboard] ❌ {err.GenerateErrorReport()}"));
    }

    public void FetchTop(System.Action<List<PlayerLeaderboardEntry>> onResult = null)
    {
        var request = new GetLeaderboardRequest
        {
            StatisticName   = statisticName,
            StartPosition   = 0,
            MaxResultsCount = topN
        };

        PlayFabClientAPI.GetLeaderboard(request,
            r =>
            {
                Debug.Log($"[Leaderboard] 🏆 Top {r.Leaderboard.Count} for '{statisticName}':");
                foreach (var entry in r.Leaderboard)
                {
                    string name = string.IsNullOrEmpty(entry.DisplayName) ? entry.PlayFabId : entry.DisplayName;
                    Debug.Log($"   #{entry.Position + 1,-3} {name}  →  {entry.StatValue}");
                }
                onResult?.Invoke(r.Leaderboard);
                OnLeaderboardRefreshed?.Invoke(r.Leaderboard);
            },
            err =>
            {
                Debug.LogError($"[Leaderboard] ❌ {err.GenerateErrorReport()}");
                onResult?.Invoke(null);
            });
    }

    /// <summary>
    /// Refresh the leaderboard a few times after a short delay so PlayFab's
    /// leaderboard read-after-write eventually catches up (it's an eventually
    /// consistent index). Safe to call from any client at end-of-game.
    /// </summary>
    public void RefreshSoon(float delaySeconds = 1.0f)
    {
        StartCoroutine(RefreshSoonCo(delaySeconds));
    }

    System.Collections.IEnumerator RefreshSoonCo(float delaySeconds)
    {
        // Multi-shot: 1s, 3s, 6s. Cheap, and covers PlayFab leaderboard lag.
        yield return new WaitForSeconds(delaySeconds);
        FetchTop();
        yield return new WaitForSeconds(2.0f);
        FetchTop();
        yield return new WaitForSeconds(3.0f);
        FetchTop();
    }
}
