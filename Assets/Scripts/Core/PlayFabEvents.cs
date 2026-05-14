using System;
using PlayFab.ClientModels;

/// <summary>
/// Central event hub used by every PlayFab service in the project.
/// Services raise events here; other services subscribe. This keeps each
/// service decoupled from the others (no service has a direct reference
/// to another).
/// </summary>
public static class PlayFabEvents
{
    public static event Action<LoginResult> OnLoginSucceeded;
    public static event Action<string>      OnLoginFailed;

    public static void RaiseLoginSucceeded(LoginResult r) => OnLoginSucceeded?.Invoke(r);
    public static void RaiseLoginFailed(string err)       => OnLoginFailed?.Invoke(err);
}
