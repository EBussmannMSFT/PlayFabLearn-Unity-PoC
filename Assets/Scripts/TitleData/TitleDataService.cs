using System.Collections.Generic;
using PlayFab;
using PlayFab.ClientModels;
using UnityEngine;

/// <summary>
/// On login, fetches ALL Title Data keys configured in the PlayFab dashboard
/// and prints them to the console. Title Data is game-wide config (one bucket
/// shared by every player) that you can change without redeploying the client.
/// </summary>
public class TitleDataService : MonoBehaviour
{
    public static Dictionary<string, string> Cache { get; private set; } = new();

    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    void HandleLogin(LoginResult _) => Fetch();

    public void Fetch()
    {
        // Empty request (no Keys filter) = "give me every public Title Data entry".
        PlayFabClientAPI.GetTitleData(
            new GetTitleDataRequest(),
            r =>
            {
                Cache = r.Data ?? new Dictionary<string, string>();
                Debug.Log($"[TitleData] ✅ Loaded {Cache.Count} key(s):");
                foreach (var p in Cache)
                    Debug.Log($"   {p.Key} = {p.Value}");
            },
            err => Debug.LogError($"[TitleData] ❌ {err.GenerateErrorReport()}"));
    }
}
