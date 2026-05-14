using System.Collections.Generic;
using PlayFab;
using PlayFab.ClientModels;
using UnityEngine;

/// <summary>
/// On login, sets the player's title DisplayName based on their customId.
///
/// The Unity Inspector cannot serialize Dictionary directly, so the mapping
/// is exposed as a List of (customId, displayName) pairs and converted to a
/// dictionary at startup.
/// </summary>
public class DisplayNameService : MonoBehaviour
{
    /// <summary>The display name currently in use on this client.</summary>
    public static string CurrentDisplayName { get; private set; }

    [System.Serializable]
    public struct NameMapping
    {
        public string customId;
        public string displayName;
    }

    [SerializeField]
    private List<NameMapping> nameMap = new List<NameMapping>
    {
        new NameMapping { customId = "learner-001", displayName = "Alice" },
        new NameMapping { customId = "learner-002", displayName = "Bob"   },
        new NameMapping { customId = "learner-003", displayName = "Carol" },
        new NameMapping { customId = "learner-004", displayName = "Dave"  },
        new NameMapping { customId = "learner-005", displayName = "Edu"  }
    };

    Dictionary<string, string> _lookup;

    void Awake()
    {
        _lookup = new Dictionary<string, string>();
        foreach (var entry in nameMap)
        {
            if (!string.IsNullOrEmpty(entry.customId))
                _lookup[entry.customId] = entry.displayName;
        }
    }

    void OnEnable()  => PlayFabEvents.OnLoginSucceeded += HandleLogin;
    void OnDisable() => PlayFabEvents.OnLoginSucceeded -= HandleLogin;

    void HandleLogin(LoginResult result)
    {
        string id = AuthService.CustomId;
        if (string.IsNullOrEmpty(id))
        {
            Debug.LogWarning("[DisplayName] AuthService.CustomId is empty; skipping.");
            return;
        }

        if (!_lookup.TryGetValue(id, out var name) || string.IsNullOrWhiteSpace(name))
        {
            // Fallback: derive a name from the PlayFabId so leaderboards still look reasonable.
            name = $"Player_{result.PlayFabId.Substring(0, 4)}";
            Debug.Log($"[DisplayName] No mapping for '{id}', using fallback '{name}'.");
        }

        SetDisplayName(name);
    }

    public void SetDisplayName(string name)
    {
        TrySetDisplayName(name, attempt: 0);
    }

    void TrySetDisplayName(string name, int attempt)
    {
        // PlayFab DisplayName limit is 25 chars; trim aggressively.
        const int MaxLen = 25;
        if (name.Length > MaxLen) name = name.Substring(0, MaxLen);

        // Set locally up-front so the UI/chat have a name immediately, even
        // before (or if) the PlayFab roundtrip completes. The API call below
        // publishes it for leaderboards.
        CurrentDisplayName = name;

        Debug.Log($"[DisplayName] Setting display name to '{name}'");
        PlayFabClientAPI.UpdateUserTitleDisplayName(
            new UpdateUserTitleDisplayNameRequest { DisplayName = name },
            r => { CurrentDisplayName = r.DisplayName; Debug.Log($"[DisplayName] ✅ DisplayName is now '{r.DisplayName}'"); },
            err =>
            {
                bool isConflict =
                    (err.HttpCode == 409) ||
                    (err.Error == PlayFabErrorCode.NameNotAvailable) ||
                    (err.ErrorMessage != null && err.ErrorMessage.Contains("already in use"));

                if (isConflict && attempt < 3)
                {
                    // Append a short pseudo-random suffix derived from EntityId
                    // so the same player gets the same suffix each run (stable),
                    // but each player gets a different one (unique).
                    string suffix = "_" + (string.IsNullOrEmpty(AuthService.EntityId)
                        ? Random.Range(10, 99).ToString()
                        : AuthService.EntityId.Substring(0, System.Math.Min(3, AuthService.EntityId.Length)));
                    string baseName = name;
                    // strip a previous suffix if we're retrying further
                    int us = baseName.LastIndexOf('_');
                    if (us > 0) baseName = baseName.Substring(0, us);
                    string newName = baseName + suffix;
                    Debug.LogWarning($"[DisplayName] ⚠️ '{name}' taken, retrying as '{newName}' (attempt {attempt + 1})");
                    TrySetDisplayName(newName, attempt + 1);
                }
                else
                {
                    Debug.LogError($"[DisplayName] ❌ {err.GenerateErrorReport()}");
                }
            });
    }
}
