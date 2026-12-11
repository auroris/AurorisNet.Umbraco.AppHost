using Umbraco.Cms.Core.Composing;

// Exercise this composer in isolation just as a site can select it.
[assembly: DisableComposer(typeof(UmbracoAppHost.Authentication.AuthenticationPlugin))]
[assembly: DisableComposer(typeof(UmbracoAppHost.BlockPreviews.BlockPreviewsPlugin))]
[assembly: DisableComposer(typeof(UmbracoAppHost.PeoplePicker.PeoplePickerPlugin))]
[assembly: DisableComposer(typeof(UmbracoAppHost.Reports.ReportsPlugin))]
[assembly: DisableComposer(typeof(UmbracoAppHost.ApplicationTheme.ApplicationThemePlugin))]
[assembly: DisableComposer(typeof(UmbracoAppHost.WebsiteTheme.WebsiteThemePlugin))]
