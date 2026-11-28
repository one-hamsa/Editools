using UnityEditor;

/// <summary>
/// Quick Play: while active, entering Play mode skips the script domain reload. The project's
/// Enter Play Mode settings are changed only for the transition into Play mode and then put back,
/// so the shared ProjectSettings values stay as committed. Static state is not reset between Play sessions.
/// Gated by Editools Settings; hooked into play mode changes only while enabled, active and the overlay is displayed.
/// </summary>
static class QuickPlay
{
	// SessionState: the project values must survive a domain reload that happens mid-transition.
	const string k_SavedKey = "Editools_QuickPlay_Saved";
	const string k_SavedOptionsEnabledKey = "Editools_QuickPlay_SavedOptionsEnabled";
	const string k_SavedOptionsKey = "Editools_QuickPlay_SavedOptions";

	static bool s_subscribed;

	internal static bool Enabled => EditoolsSettings.Current.quickPlayEnabled;

	/// <summary>Whether entering Play mode skips the domain reload. Flipped by the toolbar toggle / settings menu row.</summary>
	internal static bool Active
	{
		get => EditoolsSettings.Current.quickPlayActive;
		set
		{
			EditoolsSettings.SetBool(ref EditoolsSettings.Current.quickPlayActive, value, "Toggle Quick Play");
			Sync();
		}
	}

	/// <summary>Hooks play mode changes while enabled, active and the overlay is displayed; unhooks otherwise.</summary>
	internal static void Sync()
	{
		bool wanted = EditoolsOverlay.IsActive && Enabled && Active;
		if (wanted == s_subscribed) return;
		s_subscribed = wanted;

		if (wanted)
			EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
		else
		{
			EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
			RestoreProjectOptions();
		}
	}

	static void OnPlayModeStateChanged(PlayModeStateChange change)
	{
		if (change == PlayModeStateChange.ExitingEditMode) DisableDomainReload();
		else if (change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.EnteredEditMode) RestoreProjectOptions();
	}

	static void DisableDomainReload()
	{
		// Keeps the first saved values when a previous transition was never restored.
		if (!SessionState.GetBool(k_SavedKey, false))
		{
			SessionState.SetBool(k_SavedOptionsEnabledKey, EditorSettings.enterPlayModeOptionsEnabled);
			SessionState.SetInt(k_SavedOptionsKey, (int)EditorSettings.enterPlayModeOptions);
			SessionState.SetBool(k_SavedKey, true);
		}

		// Unity ignores the options value while Enter Play Mode Options is off.
		var options = EditorSettings.enterPlayModeOptionsEnabled ? EditorSettings.enterPlayModeOptions : EnterPlayModeOptions.None;
		EditorSettings.enterPlayModeOptionsEnabled = true;
		EditorSettings.enterPlayModeOptions = options | EnterPlayModeOptions.DisableDomainReload;
	}

	static void RestoreProjectOptions()
	{
		if (!SessionState.GetBool(k_SavedKey, false)) return;

		EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)SessionState.GetInt(k_SavedOptionsKey, 0);
		EditorSettings.enterPlayModeOptionsEnabled = SessionState.GetBool(k_SavedOptionsEnabledKey, false);
		SessionState.EraseBool(k_SavedKey);
	}
}
