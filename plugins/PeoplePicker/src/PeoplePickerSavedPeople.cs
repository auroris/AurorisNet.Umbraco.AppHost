using System.Text.RegularExpressions;
using AurorisNet.AppBlocks.Connections;

namespace UmbracoAppHost.PeoplePicker;

/// <summary>
/// Where People pickers with <see cref="PeoplePickerSettings.SavePerson"/> on record the chosen person: <c>Directory:SavedPeople</c>,
/// beside the other directory settings. Its connection, table and columns are site configuration, not page content.
/// </summary>
public sealed partial class PeoplePickerSavedPeople
{
    public const string Section = "Directory:SavedPeople";
    public const string KeyAttribute = "objectSid";

    /// <summary>The application database the table is in.</summary>
    public string Connection { get; set; } = "";
    /// <summary>The table, such as <c>ACTIVE_DIRECTORY</c> or <c>dbo.ACTIVE_DIRECTORY</c>.</summary>
    public string Table { get; set; } = "";
    /// <summary>Directory attribute to column, such as <c>objectSid</c> to <c>SID</c>. <c>objectSid</c>'s column is the key.</summary>
    public Dictionary<string, string> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether any of the three is set. A site with none saves nobody.</summary>
    public bool IsSet => Connection.Trim().Length > 0 || Table.Trim().Length > 0 || Columns.Count > 0;

    public static PeoplePickerSavedPeople Read(IConfiguration configuration)
    {
        var settings = new PeoplePickerSavedPeople();
        configuration.GetSection(Section).Bind(settings);
        settings.Connection = settings.Connection.Trim();
        settings.Table = settings.Table.Trim();
        settings.Columns = settings.Columns.ToDictionary(pair => pair.Key.Trim(), pair => pair.Value?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);
        return settings;
    }

    /// <summary>What is wrong with the settings, naming the setting, or null when they can be used or are not set.</summary>
    public string? Problem(Func<string, bool> isApplicationDatabase)
    {
        if (!IsSet) return null;
        if (Connection.Length == 0 || Table.Length == 0 || Columns.Count == 0)
            return $"Set {Section}:Connection, {Section}:Table and {Section}:Columns together, or none of them.";
        if (!TableName().IsMatch(Table) || Columns.Values.Any(column => !ColumnName().IsMatch(column)))
            return $"{Section}:Table and the columns of {Section}:Columns must be plain names, such as dbo.ACTIVE_DIRECTORY and DISPLAY_NAME.";
        if (Columns.Keys.Any(attribute => !AttributeName().IsMatch(attribute)))
            return $"{Section}:Columns must map directory attribute names, such as displayName, to columns.";
        if (!Columns.ContainsKey(KeyAttribute))
            return $"{Section}:Columns must map {KeyAttribute} to the table's key column.";
        if (Columns.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Columns.Count)
            return $"{Section}:Columns names a column more than once.";
        if (!isApplicationDatabase(Connection))
            return $"{Section}:Connection must name an application database, such as the site's {ConnectionCatalog.ApplicationConnection}.";
        return null;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}(\\.[A-Za-z_][A-Za-z0-9_]{0,127})?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableName();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnName();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeName();
}

/// <summary>Stops startup, naming the setting, when <c>Directory:SavedPeople</c> is set but cannot be used.</summary>
internal sealed class PeoplePickerSavedPeopleCheck(IConfiguration configuration, ConnectionCatalog catalog) : IAppHostStartupCheck
{
    public Task CheckAsync(AppHostStartupReport report, CancellationToken cancellationToken)
    {
        if (PeoplePickerSavedPeople.Read(configuration).Problem(catalog.IsApplicationDatabase) is { } problem)
            report.AddProblem(problem, $"Correct {PeoplePickerSavedPeople.Section} in the instance settings, or remove it to save no chosen people.");
        return Task.CompletedTask;
    }
}
