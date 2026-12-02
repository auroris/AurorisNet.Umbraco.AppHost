using System.Globalization;
using System.Text.Json;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Persistence.Repositories;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Persistence;
using File = System.IO.File;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallAccounts
{
    public static Task RestoreMembersAndAccessAsync(IServiceProvider services, string journalDirectory, CancellationToken ct)
        => RestoreStage(services, journalDirectory, "MembersAndAccess", ct, async (provider, db, data) =>
        {
            var members = provider.GetRequiredService<IMemberService>();
            var log = provider.GetRequiredService<ILoggerFactory>().CreateLogger("UmbracoAppHost.ReinstallAccounts");
            var properties = data["MemberProperties"].ToLookup(r => r.Key("memberKey"));
            var memberships = data["Memberships"].ToLookup(r => r.Key("memberKey"), r => r.Text("groupName"));
            var omitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in data["Members"])
            {
                ct.ThrowIfCancellationRequested();
                var member = members.CreateMember(row.Text("LoginName"), row.Text("Email"), row.Text("name"), row.Text("typeAlias"));
                member.Key = row.Key();
                member.CreateDate = row.Date("createDate")!.Value;
                member.UpdateDate = row.Date("updateDate")!.Value;
                RestoreAuthentication(member, row, "Password", row.Flag("isApproved"), row.Flag("isLockedOut"), "failedPasswordAttempts");
                foreach (var property in properties[member.Key])
                {
                    var alias = property.Text("Alias");
                    if (member.HasProperty(alias))
                        member.SetValue(alias, PropertyValue(property), property["languageISOCode"], property["segment"]);
                    else omitted.Add(row.Text("typeAlias") + "." + alias);
                }
                var saved = members.Save(member, row["creatorId"] is null ? -1 : row.Number("creatorId"));
                if (!saved.Success) throw new InvalidOperationException($"Could not restore member {member.Key}.");
                foreach (var group in memberships[member.Key]) members.AssignRole(member.Id, group);
            }
            if (omitted.Count > 0)
                log.LogWarning("The account archive retains values for member properties absent from the new definitions: {Aliases}",
                    string.Join(", ", omitted.Order(StringComparer.OrdinalIgnoreCase)));

            await RestoreExternalMembers(provider, db, data, ct);
            var keys = data["Members"].Concat(data["ExternalMembers"]).Select(r => r.Key()).ToHashSet();
            await RestoreLogins(provider, data, keys, ct);
            await RestoreAccess(provider, db, data, journalDirectory, ct);
        });

    private static object? PropertyValue(Row property)
    {
        if (property["intValue"] is not null) return property.Number("intValue");
        if (property["decimalValue"] is { } number) return decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (property["dateValue"] is not null) return property.Date("dateValue");
        return property["varcharValue"] ?? property["textValue"];
    }

    private static async Task RestoreExternalMembers(IServiceProvider provider, IUmbracoDatabase db, Archive data, CancellationToken ct)
    {
        var members = provider.GetRequiredService<IExternalMemberService>();
        var roles = data["ExternalMemberGroups"].ToLookup(r => r.Key("memberKey"), r => r.Text("groupName"));
        var logins = data["Logins"].ToLookup(l => l.Key("userOrMemberKey"), ExternalLoginFrom);
        foreach (var row in data["ExternalMembers"])
        {
            ct.ThrowIfCancellationRequested();
            var member = new ExternalMemberIdentity {
                Key = row.Key(), Name = row["name"], UserName = row.Text("userName"), Email = row.Text("email"),
                IsApproved = row.Flag("isApproved"), IsLockedOut = row.Flag("isLockedOut"),
                CreateDate = row.Date("createDate")!.Value, UpdateDate = row.Date("updateDate")!.Value,
                LastLoginDate = row.Date("lastLoginDate"), LastLockoutDate = row.Date("lastLockoutDate"),
                SecurityStamp = row["securityStamp"], ProfileData = row["profileData"],
            };
            if (logins[member.Key].FirstOrDefault() is { } login)
            {
                var restored = await members.CreateAsync(member, login);
                if (!restored.Success) throw new InvalidOperationException($"Could not restore external member {member.Key}: {restored.Status}.");
            }
            else
                await provider.GetRequiredService<IExternalMemberRepository>().CreateAsync(member);
            var groups = roles[member.Key].ToArray();
            if (groups.Length > 0 && !(await members.AssignRolesAsync(member.Key, groups)).Success)
                throw new InvalidOperationException($"Could not restore group memberships for external member {member.Key}.");
            // ExternalMemberService.CreateAsync timestamps every new account, even when a source date was supplied.
            await db.ExecuteAsync("UPDATE umbracoExternalMember SET createDate=@0, updateDate=@1 WHERE [key]=@2",
                [row.Date("createDate")!.Value, row.Date("updateDate")!.Value, member.Key], ct);
        }
    }

    private static async Task RestoreAccess(IServiceProvider provider, IUmbracoDatabase db, Archive data, string directory, CancellationToken ct)
    {
        using var plan = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "files-plan.json"), ct));
        var shipped = plan.RootElement.GetProperty("ShippedKeys").EnumerateArray().Select(x => x.GetGuid()).ToHashSet();
        var setAside = plan.RootElement.GetProperty("SetAsideKeys").EnumerateArray().Select(x => x.GetGuid()).ToHashSet();
        var ids = new Dictionary<Guid, int>();
        async Task<int> NodeId(Guid key)
        {
            if (ids.TryGetValue(key, out var existing)) return existing;
            var id = await db.ExecuteScalarAsync<int?>("SELECT id FROM umbracoNode WHERE uniqueId=@0", [key], ct)
                ?? throw new InvalidDataException($"Access refers to node {key}, which the new site could not resolve.");
            return ids[key] = id;
        }

        var access = provider.GetRequiredService<IPublicAccessService>();
        var content = provider.GetRequiredService<IContentService>();
        IContent Page(Guid key) => content.GetById(key)
            ?? throw new InvalidDataException($"Public access refers to page {key}, which the new site could not resolve.");
        var rules = data["AccessRules"].ToLookup(r => r.Key("accessId"));
        foreach (var row in data["Access"])
        {
            ct.ThrowIfCancellationRequested();
            var target = row.Key("protectedKey");
            if (shipped.Contains(target) || setAside.Contains(target)) continue;
            var key = row.Key("id");
            var entry = new PublicAccessEntry(Page(target), Page(row.Key("loginKey")), Page(row.Key("errorKey")), []);
            foreach (var rule in rules[key]) entry.AddRule(rule.Text("ruleValue"), rule.Text("ruleType"));
            if (!access.Save(entry).Success) throw new InvalidOperationException($"Could not restore public access for {target}.");
        }

        var languages = data["Languages"].ToLookup(r => r.Number("userGroupId"), r => r.Text("languageISOCode"));
        foreach (var group in data["Groups"])
        {
            ct.ThrowIfCancellationRequested();
            var id = group.Number("id");
            async Task<object> Start(string field) => group[field] is null ? DBNull.Value : await NodeId(group.Key(field));
            await db.ExecuteAsync("""
                UPDATE umbracoUserGroup SET startContentId=@0,startMediaId=@1,startElementId=@2 WHERE id=@3
                """, [await Start("contentKey"), await Start("mediaKey"), await Start("elementKey"), id], ct);
            await db.ExecuteAsync("DELETE FROM umbracoUserGroup2Language WHERE userGroupId=@0", [id], ct);
            await db.ExecuteAsync("DELETE FROM umbracoUserGroup2GranularPermission WHERE userGroupKey=@0", [group.Key()], ct);
            foreach (var iso in languages[id])
            {
                var language = await db.ExecuteScalarAsync<int?>("SELECT id FROM umbracoLanguage WHERE languageISOCode=@0", [iso], ct)
                    ?? throw new InvalidDataException($"User group {group.Key()} refers to missing language {iso}.");
                await db.ExecuteAsync("INSERT INTO umbracoUserGroup2Language (userGroupId,languageId) VALUES (@0,@1)", [id, language], ct);
            }
        }
        foreach (var row in data["Granular"]) await Insert(db, "umbracoUserGroup2GranularPermission", row);
        foreach (var user in data["Users"])
            await db.ExecuteAsync("DELETE FROM umbracoUserStartNode WHERE userId=@0", [user.Number("id")], ct);
        foreach (var row in data["Starts"])
            await db.ExecuteAsync("INSERT INTO umbracoUserStartNode (userId,startNode,startNodeType) VALUES (@0,@1,@2)",
                [row.Number("userId"), await NodeId(row.Key("nodeKey")), row.Number("startNodeType")], ct);
    }
}
