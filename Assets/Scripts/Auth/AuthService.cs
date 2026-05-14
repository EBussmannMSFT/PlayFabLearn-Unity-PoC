using PlayFab;
using PlayFab.ClientModels;
using UnityEngine;

/// <summary>
/// Logs the player into PlayFab on Start using a custom ID.
/// On success, broadcasts via PlayFabEvents so other services can react.
/// </summary>
public class AuthService : MonoBehaviour
{
    [SerializeField] private string customId = "";

    public static string CustomId   { get; private set; }
    public static string PlayFabId  { get; private set; }
    public static bool   IsLoggedIn { get; private set; }

    /// <summary>
    /// The title_player_account Entity ID for this player. Distinct from
    /// PlayFabId. Required by Entity-based APIs (Lobby, Matchmaking, Party,
    /// Multiplayer Servers, Economy v2, etc.).
    /// </summary>
    public static string EntityId   { get; private set; }
    public static string EntityType { get; private set; }

    void Start()
    {
        // When using Multiplayer Play Mode, set a tag on each virtual player
        // (e.g. "learner-001", "learner-002") in:
        //   Window > Multiplayer > Multiplayer Play Mode > Player N > Tags
        // We read the first tag here. Falls back to a random learner if no
        // tag is set (single-instance / Editor-only run).
        customId = ResolveCustomId();
        CustomId = customId;
        Debug.Log($"[Auth] Logging in to title {PlayFabSettings.staticSettings.TitleId} as '{customId}'");

        PlayFabClientAPI.LoginWithCustomID(
            new LoginWithCustomIDRequest { CustomId = customId, CreateAccount = true },
            OnSuccess,
            OnError);
    }

    string ResolveCustomId()
    {
        var tag = TryGetMppmTag();
        if (!string.IsNullOrEmpty(tag))
        {
            Debug.Log($"[Auth] 🏷️ MPPM tag found: '{tag}' — using as CustomId.");
            return tag;
        }

        Debug.LogWarning("[Auth] ⚠️ No MPPM tag on this player — defaulting to 'learner-001'. " +
                         "Tag virtual players in the Multiplayer Play Mode window to differentiate them.");
        return "learner-001";
    }

    /// <summary>
    /// Returns the first MPPM tag for this virtual player, or null if MPPM is
    /// not installed / no tags are set. Uses reflection so the script compiles
    /// even on machines without the Multiplayer Play Mode package.
    /// </summary>
    static string TryGetMppmTag()
    {
        // The MPPM runtime API has moved between package versions:
        //   - Unity.Multiplayer.Playmode.CurrentPlayer.ReadOnlyTags   (older)
        //   - Unity.Multiplayer.Playmode.CurrentPlayer.ReadOnlyTags   in different asm
        // Scan ALL loaded assemblies so we don't depend on the assembly name.
        System.Type currentPlayerType = null;
        var playmodeAsms = new System.Collections.Generic.List<string>();
        var playmodeTypes = new System.Collections.Generic.List<string>();
        foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
        {
            var asmName = asm.GetName().Name;
            if (asmName.IndexOf("Playmode", System.StringComparison.OrdinalIgnoreCase) >= 0
                || asmName.IndexOf("Multiplayer.Play", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                playmodeAsms.Add(asmName);
            }
            try
            {
                foreach (var t in asm.GetTypes())
                {
                    if (t.FullName != null
                        && t.FullName.IndexOf("Playmode", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        playmodeTypes.Add($"{t.FullName} (in {asmName})");
                    }
                }
                var direct = asm.GetType("Unity.Multiplayer.PlayMode.CurrentPlayer", false);
                if (direct != null && currentPlayerType == null) currentPlayerType = direct;
            }
            catch { /* dynamic assemblies, ReflectionTypeLoadException, etc. */ }
        }

        Debug.Log($"[Auth] 🔬 MPPM-ish assemblies loaded: [{string.Join(", ", playmodeAsms)}]");
        Debug.Log($"[Auth] 🔬 MPPM-ish types found ({playmodeTypes.Count}):\n  - " + string.Join("\n  - ", playmodeTypes));

        if (currentPlayerType == null)
        {
            Debug.Log("[Auth] (MPPM type 'Unity.Multiplayer.Playmode.CurrentPlayer' not found in any loaded assembly.)");
            return null;
        }

        var members = currentPlayerType.GetMembers(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Debug.Log($"[Auth] 🔬 {currentPlayerType.FullName} static members: " +
                  string.Join(", ", System.Array.ConvertAll(members, m => m.Name)));

        object value = null;
        var prop = currentPlayerType.GetProperty("ReadOnlyTags",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (prop != null)
        {
            value = prop.GetValue(null);
        }
        else
        {
            var method = currentPlayerType.GetMethod("ReadOnlyTags",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                null, System.Type.EmptyTypes, null);
            if (method != null) value = method.Invoke(null, null);
        }

        if (value == null)
        {
            Debug.Log($"[Auth] (Found {currentPlayerType.FullName} but no 'ReadOnlyTags' property/method.)");
            return null;
        }

        if (value is System.Collections.IEnumerable tags)
        {
            foreach (var tag in tags)
            {
                var s = tag?.ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            Debug.Log("[Auth] (MPPM CurrentPlayer.ReadOnlyTags is empty — no tags set on this player.)");
        }
        return null;
    }

    void OnSuccess(LoginResult result)
    {
        PlayFabId  = result.PlayFabId;
        IsLoggedIn = true;

        if (result.EntityToken?.Entity != null)
        {
            EntityId   = result.EntityToken.Entity.Id;
            EntityType = result.EntityToken.Entity.Type;
        }

        Debug.Log($"[Auth] ✅ Logged in. PlayFabId = {PlayFabId} (NewlyCreated = {result.NewlyCreated})");
        Debug.Log($"[Auth]    Entity = {EntityType}/{EntityId}");
        PlayFabEvents.RaiseLoginSucceeded(result);
    }

    void OnError(PlayFabError error)
    {
        Debug.LogError(
            $"[Auth] ❌ Login failed.\n" +
            $"        HttpCode  = {error.HttpCode} {error.HttpStatus}\n" +
            $"        ErrorCode = {error.Error} ({(int)error.Error})\n" +
            $"        Message   = {error.ErrorMessage}\n" +
            $"        Details   = {error.ErrorDetails}");
        PlayFabEvents.RaiseLoginFailed(error.GenerateErrorReport());
    }
}
