using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Umbraco.Cms.Core.Models;
using File = System.IO.File;

namespace UmbracoAppHost.Hosting;

/// <summary>The account snapshot for one reinstall journal. Only the protected payload is written to disk.</summary>
internal static partial class ReinstallAccounts
{
    private const string ArchiveFile = "accounts.protected";
    private sealed class Row : Dictionary<string, string?>
    {
        public Row() : base(StringComparer.OrdinalIgnoreCase) { }
        public string Text(string column) => this[column] ?? throw new InvalidDataException($"Missing account field {column}.");
        public int Number(string column) => int.Parse(Text(column), CultureInfo.InvariantCulture);
        public Guid Key(string column = "key") => Guid.Parse(Text(column));
        public bool Flag(string column) => Text(column) is "1" or "True" or "true";
        public DateTime? Date(string column) => this[column] is { } value
            ? DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
    }

    private sealed class Archive
    {
        public required int Version { get; init; }
        public required Dictionary<string, List<Row>> Tables { get; init; }
        public List<Row> this[string table] => Tables[table];
        public IReadOnlyDictionary<int, Guid> MemberKeys() => this["Members"].ToDictionary(x => x.Number("nodeId"), x => x.Key());
    }

    // Only account and access records cross the reinstall. Resolve content references against the original database.
    private static readonly (string Name, string Sql)[] Queries = [
        ("Users", """
            SELECT id,[key],userDisabled,userNoConsole,userName,userLogin,userPassword,passwordConfig,userEmail,
                   userLanguage,securityStampToken,failedLoginAttempts,lastLockoutDate,lastPasswordChangeDate,
                   lastLoginDate,emailConfirmedDate,invitedDate,createDate,updateDate,kind,avatar FROM umbracoUser
            """),
        ("Groups", """
            SELECT g.id,g.[key],g.userGroupAlias,g.userGroupName,g.[Description],g.userGroupDefaultPermissions,
                   g.createDate,g.updateDate,g.icon,g.hasAccessToAllLanguages,
                   g.startContentId,g.startMediaId,g.startElementId,
                   c.uniqueId AS contentKey,m.uniqueId AS mediaKey,e.uniqueId AS elementKey FROM umbracoUserGroup g
            LEFT JOIN umbracoNode c ON c.id=g.startContentId LEFT JOIN umbracoNode m ON m.id=g.startMediaId
            LEFT JOIN umbracoNode e ON e.id=g.startElementId
            """),
        ("UserGroups", "SELECT userId,userGroupId FROM umbracoUser2UserGroup"),
        ("Sections", "SELECT userGroupId,app FROM umbracoUserGroup2App"),
        ("Permissions", "SELECT userGroupKey,permission FROM umbracoUserGroup2Permission"),
        ("Granular", "SELECT userGroupKey,uniqueId,permission,context FROM umbracoUserGroup2GranularPermission"),
        ("Languages", """
            SELECT a.userGroupId,l.languageISOCode FROM umbracoUserGroup2Language a
            JOIN umbracoLanguage l ON l.id=a.languageId
            """),
        ("Starts", """
            SELECT a.userId,n.uniqueId AS nodeKey,a.startNodeType FROM umbracoUserStartNode a
            LEFT JOIN umbracoNode n ON n.id=a.startNode
            """),
        ("MemberGroups", """
            SELECT uniqueId AS [key],text AS name,nodeUser AS creatorId,createDate FROM umbracoNode
            WHERE LOWER(CAST(nodeObjectType AS varchar(36)))=@memberGroupType
            """),
        ("Members", """
            SELECT m.nodeId,m.Email,m.LoginName,m.Password,m.passwordConfig,m.securityStampToken,m.emailConfirmedDate,
                   m.failedPasswordAttempts,m.isLockedOut,m.isApproved,m.lastLoginDate,m.lastLockoutDate,m.lastPasswordChangeDate,
                   n.uniqueId AS [key],n.text AS name,n.createDate,n.nodeUser AS creatorId,
                   t.alias AS typeAlias,v.versionDate AS updateDate
            FROM cmsMember m JOIN umbracoNode n ON n.id=m.nodeId JOIN umbracoContent c ON c.nodeId=m.nodeId
            JOIN cmsContentType t ON t.nodeId=c.contentTypeId JOIN umbracoContentVersion v ON v.nodeId=m.nodeId AND v.[current]=1
            """),
        ("MemberProperties", """
            SELECT n.uniqueId AS memberKey,t.Alias,l.languageISOCode,p.segment,p.intValue,p.decimalValue,p.dateValue,p.varcharValue,p.textValue
            FROM cmsMember m JOIN umbracoNode n ON n.id=m.nodeId JOIN umbracoContentVersion v ON v.nodeId=m.nodeId AND v.[current]=1
            JOIN umbracoPropertyData p ON p.versionId=v.id JOIN cmsPropertyType t ON t.id=p.propertyTypeId
            LEFT JOIN umbracoLanguage l ON l.id=p.languageId
            """),
        ("Memberships", """
            SELECT m.uniqueId AS memberKey,g.text AS groupName FROM cmsMember2MemberGroup a
            JOIN umbracoNode m ON m.id=a.Member JOIN umbracoNode g ON g.id=a.MemberGroup
            """),
        ("ExternalMembers", """
            SELECT [key],email,userName,name,isApproved,isLockedOut,lastLoginDate,lastLockoutDate,createDate,
                   updateDate,securityStamp,profileData FROM umbracoExternalMember
            """),
        ("ExternalMemberGroups", """
            SELECT e.[key] AS memberKey,g.text AS groupName FROM umbracoExternalMember2MemberGroup a
            JOIN umbracoExternalMember e ON e.id=a.externalMemberId JOIN umbracoNode g ON g.id=a.memberGroupId
            """),
        ("Logins", "SELECT userOrMemberKey,loginProvider,providerKey,userData FROM umbracoExternalLogin"),
        ("TwoFactor", "SELECT userOrMemberKey,providerName,secret FROM umbracoTwoFactorLogin"),
        ("Access", """
            SELECT a.id,n.uniqueId AS protectedKey,l.uniqueId AS loginKey,e.uniqueId AS errorKey FROM umbracoAccess a
            LEFT JOIN umbracoNode n ON n.id=a.nodeId LEFT JOIN umbracoNode l ON l.id=a.loginNodeId LEFT JOIN umbracoNode e ON e.id=a.noAccessNodeId
            """),
        ("AccessRules", "SELECT id,accessId,ruleType,ruleValue FROM umbracoAccessRule")
    ];

    public static async Task<IReadOnlyDictionary<int, Guid>> CaptureAsync(DbConnection source, string journalDirectory,
        IDataProtectionProvider protection, CancellationToken ct)
    {
        var target = Path.Combine(journalDirectory, ArchiveFile);
        if (File.Exists(target)) return ReadMemberKeys(journalDirectory, protection);
        if (source.State != ConnectionState.Open) await source.OpenAsync(ct);
        var snapshot = new Archive { Version = 1, Tables = [] };
        await using (var transaction = await source.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            foreach (var (name, sql) in Queries)
            {
                using var command = source.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                if (name == "MemberGroups")
                {
                    var param = command.CreateParameter();
                    param.ParameterName = "@memberGroupType";
                    param.Value = UmbracoObjectTypes.MemberGroup.GetGuid().ToString("D");
                    command.Parameters.Add(param);
                }
                await using var reader = await command.ExecuteReaderAsync(ct);
                var rows = snapshot.Tables[name] = [];
                while (await reader.ReadAsync(ct))
                {
                    var row = new Row();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row.Add(reader.GetName(i), reader.GetValue(i) switch {
                            DBNull => null, DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
                            byte[] bytes when bytes.Length == 16 => new Guid(bytes).ToString("D"),
                            IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
                            string value => value, bool value => value ? "True" : "False",
                            _ => throw new InvalidDataException($"Unsupported value type in {name}.{reader.GetName(i)}.")
                        });
                    }
                    rows.Add(row);
                }
            }
            await transaction.CommitAsync(ct);
        }

        Directory.CreateDirectory(journalDirectory);
        var temporary = Path.Combine(journalDirectory, Path.GetRandomFileName());
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        try
        {
            var encrypted = Protector(journalDirectory, protection).Protect(plaintext);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(encrypted, ct);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
        return ReadMemberKeys(journalDirectory, protection);
    }

    public static IReadOnlyDictionary<int, Guid> ReadMemberKeys(string journalDirectory, IDataProtectionProvider protection)
        => Read(journalDirectory, protection).MemberKeys();

    private static IDataProtector Protector(string directory, IDataProtectionProvider provider)
        => provider.CreateProtector("UmbracoAppHost.ReinstallAccounts.v1", new DirectoryInfo(directory).Name);

    private static Archive Read(string directory, IDataProtectionProvider protection)
    {
        var bytes = Protector(directory, protection).Unprotect(File.ReadAllBytes(Path.Combine(directory, ArchiveFile)));
        try
        {
            var data = JsonSerializer.Deserialize<Archive>(bytes);
            if (data is not { Version: 1 } || Queries.Any(q => !data.Tables.ContainsKey(q.Name)))
                throw new InvalidDataException("The reinstall account archive is incomplete or uses an unsupported format.");
            if (!data["Users"].Any(u => u.Number("id") == -1 && u.Key() == Umbraco.Cms.Core.Constants.Security.SuperUserKey))
                throw new InvalidDataException("The account archive is missing the built-in administrator.");
            foreach (var group in data["Groups"])
            {
                if ((group["startContentId"] != null && group["contentKey"] == null)
                    || (group["startMediaId"] != null && group["mediaKey"] == null)
                    || (group["startElementId"] != null && group["elementKey"] == null))
                    throw new InvalidDataException($"User group {group.Key()} has an unresolved start node.");
            }
            foreach (var start in data["Starts"]) _ = start.Key("nodeKey");
            foreach (var entry in data["Access"])
            {
                _ = entry.Key("protectedKey");
                _ = entry.Key("loginKey");
                _ = entry.Key("errorKey");
            }
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
