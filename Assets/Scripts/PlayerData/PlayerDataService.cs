using System.Collections.Generic;
using PlayFab;
using PlayFab.ClientModels;
using UnityEngine;

/// <summary>
/// On login, writes a few sample keys to the player's User Data and reads them back.
/// User Data is per-player key/value storage in the PlayFab cloud.
/// </summary>
public class PlayerDataService : MonoBehaviour
{
    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    void HandleLogin(LoginResult _)
    {
        Save(new Dictionary<string, string>
        {
            { "level",         "7" },
            { "lastZone",      "ForestRuins" },
            { "favoriteColor", "blue" }
        });
    }

    public void Save(Dictionary<string, string> data)
    {
        PlayFabClientAPI.UpdateUserData(
            new UpdateUserDataRequest { Data = data },
            _ =>
            {
                Debug.Log("[PlayerData] ✅ Saved");
                LoadAll();
            },
            err => Debug.LogError($"[PlayerData] ❌ {err.GenerateErrorReport()}"));
    }

    public void LoadAll()
    {
        PlayFabClientAPI.GetUserData(
            new GetUserDataRequest(),
            r =>
            {
                Debug.Log($"[PlayerData] ✅ Loaded {r.Data.Count} keys:");
                foreach (var p in r.Data)
                    Debug.Log($"   {p.Key} = {p.Value.Value}  (last updated {p.Value.LastUpdated})");
            },
            err => Debug.LogError($"[PlayerData] ❌ {err.GenerateErrorReport()}"));
    }
}
