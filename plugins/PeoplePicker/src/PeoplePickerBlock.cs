using AurorisNet.AppBlocks.AccountPickers;
using IdentityServer.Directory;

namespace UmbracoAppHost.PeoplePicker;

/// <param name="userRoot">The search root a picker without one of its own uses: <c>Directory:UserRoot</c>.</param>
/// <param name="savesPeople">Whether the site sets <c>Directory:SavedPeople</c>; when false, a picker that saves the chosen person is refused.
/// Null does not check.</param>
public sealed class PeoplePickerBlock(string userRoot = "", bool? savesPeople = null) : AccountPickerBlock
{
    public const string AliasName = "appPeoplePicker";
    public const string SavingNotSetUp = "Saving chosen people is not set up on this site. Ask an administrator to set Directory:SavedPeople.";
    public override string Alias => AliasName;
    public override string ViewPath => "~/Views/Partials/PeoplePicker.cshtml";

    public override PeoplePickerSettings ReadSettings(Func<string, string> value)
    {
        PeoplePickerSettings settings;
        try { settings = PeoplePickerSettings.Read(value, userRoot); }
        catch (DirectoryQueryException error) { throw new AccountPickerException(error.Message); }
        if (settings.SavePerson && savesPeople == false) throw new AccountPickerException(SavingNotSetUp);
        return settings;
    }
}
