using UnityEditor;

/// <summary>Menu toggle for <see cref="GreyBakeLog"/>.</summary>
static class GreyBakeLogMenu
{
    const string k_MenuPath = "One Hamsa/Editools/Greybox/Log Grey Bakes";

    [MenuItem(k_MenuPath, priority = 20)]
    static void Toggle() => GreyBakeLog.Enabled = !GreyBakeLog.Enabled;

    [MenuItem(k_MenuPath, isValidateFunction: true)]
    static bool Validate()
    {
        Menu.SetChecked(k_MenuPath, GreyBakeLog.Enabled);
        return true;
    }
}
