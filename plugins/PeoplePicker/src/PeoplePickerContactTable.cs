using System.Data.Common;
using AurorisNet.AppBlocks.AccountPickers;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.Forms;
using Microsoft.Extensions.Logging;

namespace UmbracoAppHost.PeoplePicker;

/// <summary>
/// Writes a person chosen in a People picker with <see cref="PeoplePickerSettings.SavePerson"/> on to the table
/// <c>Directory:SavedPeople</c> names, when the selection passes save-time validation: an UPDATE by SID, an INSERT when no row
/// changed, and the UPDATE again when the INSERT loses a race on the key. Only the attributes the picker returns are written, so
/// a column another picker filled stays as it is.
/// </summary>
public sealed class PeoplePickerContactTable(IConfiguration configuration, IApplicationConnectionFactory connections,
    ILogger<PeoplePickerContactTable> logger) : IPeoplePickerSelectionObserver
{
    public const string Refusal = "The chosen person could not be recorded. Try again in a moment.";

    public async Task SelectedAsync(FormExecutionContext context, PeoplePickerDefinition picker, PeoplePickerResult selection, CancellationToken ct)
    {
        var saved = PeoplePickerSavedPeople.Read(configuration);
        if (!picker.Settings.SavePerson || !saved.IsSet) return;
        var person = selection.Person;
        var key = saved.Columns[PeoplePickerSavedPeople.KeyAttribute];
        var values = saved.Columns.Where(column => !column.Key.Equals(PeoplePickerSavedPeople.KeyAttribute, StringComparison.OrdinalIgnoreCase)
                && picker.Settings.ReturnedAttributes.Contains(column.Key, StringComparer.OrdinalIgnoreCase))
            .Select(column => (Column: column.Value, Value: PeoplePickerSettings.Attribute(person, column.Key)?.Trim() is { Length: > 0 } text ? text : null))
            .ToArray();
        try
        {
            await using var connection = connections.CreateConnection(saved.Connection);
            await connection.OpenAsync(ct);
            var dialect = connections.Dialect(saved.Connection);
            var prefix = dialect is DatabaseDialect.Oracle or DatabaseDialect.Oracle11g ? ":" : "@";
            string Quote(string name) => string.Join('.', name.Split('.').Select(part => dialect == DatabaseDialect.SqlServer ? $"[{part}]" : $"\"{part}\""));
            var table = Quote(saved.Table);
            async Task<int> RunAsync(string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                Add(command, prefix + "k", person.Sid);
                for (var i = 0; i < values.Length; i++) Add(command, prefix + "v" + i, values[i].Value);
                return await command.ExecuteNonQueryAsync(ct);
            }
            // With nothing but the key to write, an existing row needs nothing, and a missing one gets the key.
            var update = values.Length == 0
                ? $"UPDATE {table} SET {Quote(key)} = {prefix}k WHERE {Quote(key)} = {prefix}k"
                : $"UPDATE {table} SET {string.Join(", ", values.Select((value, i) => $"{Quote(value.Column)} = {prefix}v{i}"))} WHERE {Quote(key)} = {prefix}k";
            if (await RunAsync(update) > 0) return;
            try
            {
                await RunAsync($"INSERT INTO {table} ({string.Join(", ", new[] { Quote(key) }.Concat(values.Select(value => Quote(value.Column))))}) "
                    + $"VALUES ({string.Join(", ", new[] { prefix + "k" }.Concat(values.Select((_, i) => prefix + "v" + i)))})");
            }
            // Two saves can meet a person for the first time together; the second insert fails on the key.
            catch (DbException) when (!ct.IsCancellationRequested)
            {
                if (await RunAsync(update) == 0) throw;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "The chosen person could not be written to {Table} on connection {Connection}.", saved.Table, saved.Connection);
            throw new AccountPickerException(Refusal, unavailable: true);
        }
    }

    private static void Add(DbCommand command, string name, string? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
