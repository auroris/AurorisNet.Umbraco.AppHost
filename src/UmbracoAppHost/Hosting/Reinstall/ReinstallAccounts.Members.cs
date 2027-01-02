using System.Globalization;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Persistence.Repositories;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Persistence;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallAccounts
{
    public static async Task<ReinstallReport> RestoreMembersAndAccessAsync(IServiceProvider services, byte[] accounts,
        ReinstallFiles.Manifest shipped, ReinstallReport report, CancellationToken ct)
    {
        var skipped = new List<string>();
        var fallback = new List<string>();
        var omitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await RestoreStage(services, accounts, ct, async (provider, db, data) =>
        {
            var types = provider.GetRequiredService<IMemberTypeService>();
            var keys = new HashSet<Guid>();
            var members = provider.GetRequiredService<IMemberService>();
            var properties = data["MemberProperties"].ToLookup(r => r.Key("memberKey"));
            var memberships = data["Memberships"].ToLookup(r => r.Key("memberKey"), r => r.Text("groupName"));
            foreach (var row in data["Members"])
            {
                ct.ThrowIfCancellationRequested();
                var alias = row.Text("typeAlias");
                var description = $"{row.Text("name")} ({row.Key()}): {alias}";
                if (types.Get(alias) is null)
                {
                    alias = Constants.Conventions.MemberTypes.DefaultAlias;
                    if (types.Get(alias) is null)
                    {
                        skipped.Add(description);
                        continue;
                    }
                    fallback.Add(description);
                }
                var member = members.CreateMember(row.Text("LoginName"), row.Text("Email"), row.Text("name"), alias);
                member.Key = row.Key();
                member.CreateDate = row.Date("createDate")!.Value;
                member.UpdateDate = row.Date("updateDate")!.Value;
                RestoreAuthentication(member, row, "Password", row.Flag("isApproved"), row.Flag("isLockedOut"), "failedPasswordAttempts");
                foreach (var property in properties[member.Key])
                {
                    var propertyAlias = property.Text("Alias");
                    if (member.HasProperty(propertyAlias))
                        member.SetValue(propertyAlias, PropertyValue(property), property["languageISOCode"], property["segment"]);
                    else omitted.Add(member.Key + "." + propertyAlias);
                }
                var saved = members.Save(member, row["creatorId"] is null ? -1 : row.Number("creatorId"));
                if (!saved.Success) throw new InvalidOperationException($"Could not restore member {member.Key}.");
                keys.Add(member.Key);
                foreach (var group in memberships[member.Key]) members.AssignRole(member.Id, group);
            }
            await RestoreExternalMembers(provider, db, data, ct);
            keys.UnionWith(data["ExternalMembers"].Select(r => r.Key()));
            await RestoreLogins(provider, data, keys, ct);
            report = await RestoreAccess(provider, db, data, shipped, report, ct);
        });
        return report with { SkippedMembers = [.. skipped], MembersWithDefaultType = [.. fallback], DiscardedPropertyValues = [.. omitted] };
    }

    internal static object? PropertyValue(Row property)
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

    private static async Task<ReinstallReport> RestoreAccess(IServiceProvider provider, IUmbracoDatabase db, Archive data,
        ReinstallFiles.Manifest shipped, ReinstallReport report, CancellationToken ct)
    {
        var skippedAccess = new List<string>();
        var unprotected = new List<string>();
        var discarded = new List<string>();
        var starts = new List<string>();
        var missingLanguages = new List<string>();
        var permissions = new List<string>();
        var registered = shipped.RegisteredKeys.ToHashSet();
        var ids = new Dictionary<Guid, int?>();
        async Task<int?> NodeId(string? value)
        {
            if (!Guid.TryParse(value, out var key)) return null;
            if (ids.TryGetValue(key, out var existing)) return existing;
            return ids[key] = await db.ExecuteScalarAsync<int?>("SELECT id FROM umbracoNode WHERE uniqueId=@0", [key], ct);
        }

        var access = provider.GetRequiredService<IPublicAccessService>();
        var content = provider.GetRequiredService<IContentService>();
        IContent? Page(string? value) => Guid.TryParse(value, out var key) ? content.GetById(key) : null;
        var rules = data["AccessRules"].ToLookup(r => r.Key("accessId"));
        foreach (var row in data["Access"])
        {
            ct.ThrowIfCancellationRequested();
            var page = Page(row["protectedKey"]);
            var key = row.Key("id");
            if (page is null)
            {
                skippedAccess.Add($"Public access ({key}): missing protected page {row["protectedKey"]}");
                continue;
            }
            if (registered.Contains(page.Key))
            {
                discarded.Add($"{page.Name} ({page.Key}): shipped page access rule");
                continue;
            }
            var login = Page(row["loginKey"]);
            var error = Page(row["errorKey"]);
            if (login is null || error is null)
            {
                if (login is null) unprotected.Add($"{page.Name} ({page.Key}) needs sign-in page {row["loginKey"]}");
                if (error is null) unprotected.Add($"{page.Name} ({page.Key}) needs access-denied page {row["errorKey"]}");
                continue;
            }
            var entry = new PublicAccessEntry(page, login, error, []);
            foreach (var rule in rules[key]) entry.AddRule(rule.Text("ruleValue"), rule.Text("ruleType"));
            if (!access.Save(entry).Success) throw new InvalidOperationException($"Could not restore public access for {page.Key}.");
        }

        var languages = data["Languages"].ToLookup(r => r.Number("userGroupId"), r => r.Text("languageISOCode"));
        var blueprints = data.Optional(NewInUmbraco19).Where(row => row["startDocumentBlueprintId"] is not (null or "-1"))
            .ToDictionary(row => row.Number("id"), row => row["blueprintKey"]);
        foreach (var group in data["Groups"])
        {
            ct.ThrowIfCancellationRequested();
            var id = group.Number("id");
            async Task<object> Start(string field, string original)
            {
                if (group[original] is null) return DBNull.Value;
                if (await NodeId(group[field]) is { } node) return node;
                starts.Add($"{group.Text("userGroupName")} ({group.Key()}): {original} {group[field] ?? group[original]}");
                return DBNull.Value;
            }
            await db.ExecuteAsync("""
                UPDATE umbracoUserGroup SET startContentId=@0,startMediaId=@1,startElementId=@2 WHERE id=@3
                """, [await Start("contentKey", "startContentId"), await Start("mediaKey", "startMediaId"), await Start("elementKey", "startElementId"), id], ct);
            if (blueprints.GetValueOrDefault(id) is { } blueprint)
                if (await NodeId(blueprint) is { } node) await db.ExecuteAsync("UPDATE umbracoUserGroup SET startDocumentBlueprintId=@0 WHERE id=@1", [node, id], ct);
                else starts.Add($"{group.Text("userGroupName")} ({group.Key()}): startDocumentBlueprintId {blueprint}");
            await db.ExecuteAsync("DELETE FROM umbracoUserGroup2Language WHERE userGroupId=@0", [id], ct);
            await db.ExecuteAsync("DELETE FROM umbracoUserGroup2GranularPermission WHERE userGroupKey=@0", [group.Key()], ct);
            foreach (var iso in languages[id])
            {
                var language = await db.ExecuteScalarAsync<int?>("SELECT id FROM umbracoLanguage WHERE languageISOCode=@0", [iso], ct);
                if (language is null)
                {
                    missingLanguages.Add($"{group.Text("userGroupName")} ({group.Key()}): {iso}");
                    continue;
                }
                await db.ExecuteAsync("INSERT INTO umbracoUserGroup2Language (userGroupId,languageId) VALUES (@0,@1)", [id, language.Value], ct);
            }
        }
        var columns = Columns(db)["umbracoUserGroup2GranularPermission"];
        foreach (var row in data["Granular"])
        {
            if (row["uniqueId"] is not null && await NodeId(row["uniqueId"]) is null)
                permissions.Add($"User group ({row["userGroupKey"]}): {row["permission"]} on missing node {row["uniqueId"]}");
            else await Insert(db, "umbracoUserGroup2GranularPermission", row, columns);
        }
        foreach (var user in data["Users"])
            await db.ExecuteAsync("DELETE FROM umbracoUserStartNode WHERE userId=@0", [user.Number("id")], ct);
        var users = data["Users"].ToDictionary(u => u.Number("id"));
        foreach (var row in data["Starts"])
        {
            var user = users[row.Number("userId")];
            if (await NodeId(row["nodeKey"]) is not { } node)
            {
                starts.Add($"{user.Text("userName")} ({user.Key()}): missing start node {row["nodeKey"]}");
                continue;
            }
            await db.ExecuteAsync("INSERT INTO umbracoUserStartNode (userId,startNode,startNodeType) VALUES (@0,@1,@2)",
                [row.Number("userId"), node, row.Number("startNodeType")], ct);
        }
        return report with { UnprotectedPages = [.. unprotected], SkippedAccess = [.. skippedAccess], SkippedPermissions = [.. permissions],
            SkippedStartNodes = [.. starts], SkippedLanguages = [.. missingLanguages], DiscardedShippedPageRules = [.. discarded] };
    }
}
