using AurorisNet.AppBlocks.AccountPickers;
using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core.Composing;

namespace UmbracoAppHost.PeoplePicker;

/// <summary>Publishes the directory-backed account picker and its original lookup route.</summary>
[AppHostPackageManifest("PeoplePicker")]
public sealed class PeoplePickerPlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        builder.Services.AddSingleton<IAppBlockPlugin>(services =>
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            return new PeoplePickerBlock(configuration["Directory:UserRoot"] ?? "", PeoplePickerSavedPeople.Read(configuration).IsSet);
        });
        // A host may replace AppBlocks' default grid with its own selection of form fields.
        builder.Services.AddSingleton(new BlockGridAllowance("AppBlocks: Forms container", PeoplePickerBlock.AliasName,
            Group: "Form fields", RestrictToGroupAreas: true));
        builder.Services.AddSingleton(new PageGridBlock(PeoplePickerBlock.AliasName, FormField: true));
    }

    public void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration)
    {
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PeoplePickerController).Assembly);
        builder.Services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.TryAddSingleton<IPeoplePickerDirectory, PeoplePickerDirectory>();
        builder.Services.AddSingleton<PeoplePickerCache>();
        builder.Services.AddScoped<PeoplePickerService>();
        builder.Services.AddKeyedScoped<IAccountPickerProvider>(PeoplePickerBlock.AliasName,
            (services, _) => services.GetRequiredService<PeoplePickerService>());
        // Pickers with Save the chosen person on write to the table Directory:SavedPeople names, which startup checks.
        builder.Services.AddScoped<IPeoplePickerSelectionObserver, PeoplePickerContactTable>();
        builder.Services.AddAppHostStartupCheck<PeoplePickerSavedPeopleCheck>();
    }
}
