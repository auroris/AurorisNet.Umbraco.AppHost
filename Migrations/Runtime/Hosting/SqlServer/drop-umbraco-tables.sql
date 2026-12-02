-- Umbraco 18.3.2. Execute as the site account on a dedicated connection to its CMS database.
-- The caller has finished inspection and export and holds the instance lease.
SET XACT_ABORT ON;

DECLARE @schema sysname = SCHEMA_NAME();
DECLARE @tables TABLE (dropOrder int PRIMARY KEY, tableName sysname UNIQUE);

-- OpenIddict first, followed by the reverse of DatabaseSchemaCreator's table creation order.
INSERT INTO @tables (dropOrder, tableName) VALUES
    (1, N'umbracoOpenIddictTokens'),
    (2, N'umbracoOpenIddictAuthorizations'),
    (3, N'umbracoOpenIddictScopes'),
    (4, N'umbracoOpenIddictApplications'),
    (5, N'umbracoRepositoryCacheVersion'),
    (6, N'umbracoLastSynced'),
    (7, N'umbracoDistributedJob'),
    (8, N'umbracoLongRunningOperation'),
    (9, N'umbracoUserData'),
    (10, N'umbracoWebhookRequest'),
    (11, N'umbracoWebhookLog'),
    (12, N'umbracoWebhook2Headers'),
    (13, N'umbracoWebhook2Events'),
    (14, N'umbracoWebhook2ContentTypeKeys'),
    (15, N'umbracoWebhook'),
    (16, N'umbracoUserGroup2Language'),
    (17, N'umbracoCreatedPackageSchema'),
    (18, N'umbracoContentVersionCleanupPolicy'),
    (19, N'umbracoLogViewerQuery'),
    (20, N'umbracoContentSchedule'),
    (21, N'umbracoElementCultureVariation'),
    (22, N'umbracoDocumentCultureVariation'),
    (23, N'umbracoContentVersionCultureVariation'),
    (24, N'umbracoAudit'),
    (25, N'umbracoConsent'),
    (26, N'umbracoUserLogin'),
    (27, N'umbracoKeyValue'),
    (28, N'umbracoDocumentUrlAlias'),
    (29, N'umbracoDocumentUrl'),
    (30, N'umbracoElementVersion'),
    (31, N'umbracoDocumentVersion'),
    (32, N'cmsContentNu'),
    (33, N'umbracoUserStartNode'),
    (34, N'umbracoUserGroup2GranularPermission'),
    (35, N'umbracoUserGroup2Permission'),
    (36, N'umbracoUserGroup2App'),
    (37, N'umbracoUser2UserGroup'),
    (38, N'umbracoUserGroup'),
    (39, N'umbracoLock'),
    (40, N'umbracoRedirectUrl'),
    (41, N'umbracoTwoFactorLogin'),
    (42, N'umbracoExternalLoginToken'),
    (43, N'umbracoExternalLogin'),
    (44, N'umbracoCacheInstruction'),
    (45, N'umbracoAccessRule'),
    (46, N'umbracoAccess'),
    (47, N'umbracoServer'),
    (48, N'umbracoUser2ClientId'),
    (49, N'umbracoUser2NodeNotify'),
    (50, N'cmsContentTypeAllowedContentType'),
    (51, N'cmsContentType2ContentType'),
    (52, N'cmsTagRelationship'),
    (53, N'cmsTags'),
    (54, N'umbracoRelation'),
    (55, N'umbracoRelationType'),
    (56, N'umbracoPropertyData'),
    (57, N'cmsPropertyType'),
    (58, N'cmsPropertyTypeGroup'),
    (59, N'umbracoExternalMember2MemberGroup'),
    (60, N'umbracoExternalMember'),
    (61, N'cmsMember2MemberGroup'),
    (62, N'cmsMember'),
    (63, N'cmsMemberType'),
    (64, N'umbracoLog'),
    (65, N'umbracoDomain'),
    (66, N'cmsLanguageText'),
    (67, N'umbracoLanguage'),
    (68, N'cmsDictionary'),
    (69, N'umbracoDataType'),
    (70, N'cmsDocumentType'),
    (71, N'umbracoElement'),
    (72, N'umbracoDocument'),
    (73, N'umbracoMediaVersion'),
    (74, N'umbracoContentVersion'),
    (75, N'umbracoContent'),
    (76, N'cmsTemplate'),
    (77, N'cmsContentType'),
    (78, N'umbracoNode'),
    (79, N'umbracoUser');

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @dropTables nvarchar(max);
    SELECT @dropTables = N'DROP TABLE IF EXISTS ' +
        STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(@schema) + N'.' + QUOTENAME(tableName)), N', ')
        WITHIN GROUP (ORDER BY dropOrder)
    FROM @tables;
    EXEC sys.sp_executesql @dropTables;

    -- Other DbContexts can share this table. Remove only the migrations of Umbraco's SQL Server provider.
    DECLARE @history nvarchar(517) = QUOTENAME(@schema) + N'.[__EFMigrationsHistory]';
    IF OBJECT_ID(@history, N'U') IS NOT NULL
    BEGIN
        DECLARE @deleteHistory nvarchar(max) = N'DELETE FROM ' + @history + N'
            WHERE [MigrationId] IN (
                N''20230622184303_InitialCreate'',
                N''20230807654321_AddOpenIddict'',
                N''20240403140654_UpdateOpenIddictToV5'',
                N''20251006140751_UpdateOpenIddictToV7'');';
        EXEC sys.sp_executesql @deleteHistory;
    END;

    IF EXISTS (SELECT 1 FROM @tables
               WHERE OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(tableName), N'U') IS NOT NULL)
        THROW 50001, 'Umbraco tables remain after the schema drop.', 1;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
