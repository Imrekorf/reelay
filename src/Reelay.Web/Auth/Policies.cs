namespace Reelay.Web.Auth;

public static class Policies
{
    /// <summary>Settings, providers, API keys: requires Auth:AdminRole.</summary>
    public const string Admin = "reelay-admin-policy";

    public const string RoleClaimType = "role";
    public const string NameClaimType = "preferred_username";
}
