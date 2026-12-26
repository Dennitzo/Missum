using Missum.Core.Extensions;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Infrastructure;
using Missum.Infrastructure.Repositories;
using Missum.Infrastructure.Settings;
using Missum.Infrastructure.Storage;

namespace Missum.Tests;

/// <summary>
/// Migration 64: Claude Design chats and projects leave Missum (folders on disk stay), prompt triggers and run actions
/// of the removed tools go, audiobook chapters stay as ordinary messages; settings that pointed at Claude Design open Codex.
/// </summary>
public sealed class RemovedToolsMigrationTests
{
    [Fact]
    public async Task ClaudeDesignChatsAndRemovedToolsAreClearedWhileOtherChatsStay()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var keep = await chats.CreateSessionAsync("Codex bleibt", ChatMode.Coding);
        var story = await chats.CreateSessionAsync("Geschichte", ChatMode.General);
        var chapter = await chats.AddMessageAsync(story.Id, ChatRole.Assistant, "Kapitel eins", MessageStatus.Completed);
        var folder = Directory.CreateDirectory(Path.Combine(environment.Directory, "MissumDomain")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<h1>bleibt</h1>");
        var designGroup = Guid.NewGuid();
        var designSession = Guid.NewGuid();
        var trigger = Guid.NewGuid();

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = environment.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM schema_migrations WHERE version=64;
                INSERT INTO chat_session_groups(id,name,is_collapsed,created_at,workspace_path,chat_mode)
                VALUES($group,'MissumDomain',0,$now,$folder,'webdesign');
                INSERT INTO chat_sessions(id,title,created_at,updated_at,chat_mode,session_group_id,webdesign_enabled)
                VALUES($design,'Design',$now,$now,'webdesign',$group,1);
                INSERT INTO prompt_triggers(id,extension_action_id,action,phrase,description,match_mode,is_enabled,priority,revision,created_at,updated_at)
                VALUES($trigger,'builtin.audiobook/create','audiobook','Hörbuch erstellen','alt','prefix',1,190,1,$now,$now);
                UPDATE chat_messages SET content_profile='audiobook' WHERE id=$chapter;
                UPDATE chat_sessions SET persistent_extension_action_id='builtin.audiobook/create' WHERE id=$story;
                """;
            command.Parameters.AddWithValue("$group", designGroup.ToString("D"));
            command.Parameters.AddWithValue("$design", designSession.ToString("D"));
            command.Parameters.AddWithValue("$trigger", trigger.ToString("D"));
            command.Parameters.AddWithValue("$chapter", chapter.Id.ToString("D"));
            command.Parameters.AddWithValue("$story", story.Id.ToString("D"));
            command.Parameters.AddWithValue("$folder", folder);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteDatabase(new MissumInfrastructureOptions { DataDirectory = environment.Directory }, NullLogger<SqliteDatabase>.Instance);
        await reopened.InitializeAsync();
        var restored = new SqliteChatRepository(reopened);
        var sessions = await restored.ListSessionsAsync();
        Assert.DoesNotContain(sessions, session => session.Id == designSession);
        Assert.Contains(sessions, session => session.Id == keep.Id);
        Assert.DoesNotContain(await restored.ListSessionGroupsAsync(), group => group.Id == designGroup);
        Assert.True(File.Exists(Path.Combine(folder, "index.html")));
        var migratedChapter = Assert.IsType<ChatMessage>(await restored.GetMessageAsync(chapter.Id));
        Assert.Equal("Kapitel eins", migratedChapter.Content);
        Assert.Equal(MessageContentProfile.General, migratedChapter.ContentProfile);
        Assert.Null((await restored.GetSessionAsync(story.Id))!.PersistentExtensionActionId);
        Assert.DoesNotContain(await new SqlitePromptTriggerRepository(reopened).ListAsync(), item => item.Id == trigger);
        Assert.True(await reopened.CheckIntegrityAsync());
    }

    [Fact]
    public async Task SettingsThatOpenedClaudeDesignOpenCodex()
    {
        var directory = Directory.CreateTempSubdirectory("missum-settings-").FullName;
        try
        {
            var options = new MissumInfrastructureOptions { DataDirectory = directory };
            var path = Path.Combine(directory, options.SettingsFileName);
            await File.WriteAllTextAsync(path,
                """{"selectedChatMode":"webdesign","activeWebdesignSessionId":"c1d96913-b922-417b-ab03-bd4b64c41af2","language":"en"}""",
                Encoding.UTF8);
            using var store = new JsonSettingsStore(options);
            var settings = await store.LoadAsync();
            // Without the migration the unknown mode would fail and Missum would fall back to default settings.
            Assert.Equal(ChatMode.Coding, settings.SelectedChatMode);
            Assert.Equal("en", settings.Language);
            Assert.DoesNotContain("webdesign", await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task CompanyModeChatsAreRemovedWhileOtherChatsStay()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var keep = await chats.CreateSessionAsync("Codex bleibt", ChatMode.Coding);
        var group = Guid.NewGuid();
        var session = Guid.NewGuid();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = environment.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // A database of the former mode „Unternehmen“ (migration 65 allowed 'management').
            command.CommandText = """
                PRAGMA ignore_check_constraints=ON;
                DELETE FROM schema_migrations WHERE version=66;
                INSERT INTO chat_session_groups(id,name,is_collapsed,created_at,workspace_path,chat_mode)
                VALUES($group,'Firma',0,$now,NULL,'management');
                INSERT INTO chat_sessions(id,title,created_at,updated_at,chat_mode,session_group_id)
                VALUES($session,'Geschäftsführung · Betrieb',$now,$now,'management',$group);
                INSERT INTO chat_messages(id,session_id,role,content,status,created_at,updated_at)
                VALUES($message,$session,'user','Weisung','completed',$now,$now);
                PRAGMA ignore_check_constraints=OFF;
                """;
            command.Parameters.AddWithValue("$group", group.ToString("D"));
            command.Parameters.AddWithValue("$session", session.ToString("D"));
            command.Parameters.AddWithValue("$message", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteDatabase(new MissumInfrastructureOptions { DataDirectory = environment.Directory }, NullLogger<SqliteDatabase>.Instance);
        await reopened.InitializeAsync();
        var restored = new SqliteChatRepository(reopened);
        var sessions = await restored.ListSessionsAsync();
        Assert.DoesNotContain(sessions, item => item.Id == session);
        Assert.Contains(sessions, item => item.Id == keep.Id);
        Assert.DoesNotContain(await restored.ListSessionGroupsAsync(), item => item.Id == group);
        Assert.True(await reopened.CheckIntegrityAsync());
    }

    [Fact]
    public async Task SettingsThatOpenedTheCompanyModeOpenCodex()
    {
        var directory = Directory.CreateTempSubdirectory("missum-settings-").FullName;
        try
        {
            var options = new MissumInfrastructureOptions { DataDirectory = directory };
            var path = Path.Combine(directory, options.SettingsFileName);
            await File.WriteAllTextAsync(path,
                """{"selectedChatMode":"management","activeManagementSessionId":"c1d96913-b922-417b-ab03-bd4b64c41af2","language":"en"}""",
                Encoding.UTF8);
            using var store = new JsonSettingsStore(options);
            var settings = await store.LoadAsync();
            Assert.Equal(ChatMode.Coding, settings.SelectedChatMode);
            Assert.Equal("en", settings.Language);
            Assert.DoesNotContain("management", await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task MeetingsAndCompanyChatsAreRemovedWithTheProjectSessionsTheCompanyCreated()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var keep = await chats.CreateSessionAsync("Codex bleibt", ChatMode.Coding);
        var keptMessage = await chats.AddMessageAsync(keep.Id, ChatRole.User, "Bleibt", MessageStatus.Completed);
        var project = await chats.CreateSessionAsync("Missum Labs - MissumDomain", ChatMode.Coding);
        var projectGroup = Guid.NewGuid();
        var meetingGroup = Guid.NewGuid();
        var meeting = Guid.NewGuid();
        var company = Guid.NewGuid();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = environment.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // A database before migration 70: both modes, the company tables and a project session of the company.
            command.CommandText = """
                PRAGMA ignore_check_constraints=ON;
                DELETE FROM schema_migrations WHERE version=70;
                DROP TABLE IF EXISTS removed_mode_cleanup;
                CREATE TABLE companies(id TEXT PRIMARY KEY, workspace_path TEXT NOT NULL, name TEXT NOT NULL) STRICT;
                CREATE TABLE company_process_entries(id TEXT PRIMARY KEY, company_id TEXT NOT NULL REFERENCES companies(id) ON DELETE CASCADE) STRICT;
                CREATE TABLE company_projects(id TEXT PRIMARY KEY, company_id TEXT NOT NULL REFERENCES companies(id) ON DELETE CASCADE,
                    workspace_path TEXT NOT NULL, is_owned INTEGER NOT NULL DEFAULT 0, session_id TEXT) STRICT;
                CREATE TABLE company_tasks(id TEXT PRIMARY KEY, company_id TEXT NOT NULL REFERENCES companies(id) ON DELETE CASCADE,
                    project_id TEXT REFERENCES company_projects(id) ON DELETE SET NULL, session_id TEXT NOT NULL) STRICT;
                INSERT INTO companies VALUES('c','C:\Firma\MissumLabs','Missum Labs');
                INSERT INTO company_projects VALUES('p','c','C:\Firma\MissumDomain',0,$project);
                INSERT INTO company_tasks VALUES('t','c','p',$project);
                INSERT INTO chat_session_groups(id,name,is_collapsed,created_at,workspace_path,chat_mode) VALUES
                    ($meetingGroup,'Meeting',0,$now,NULL,'claudemeetings'),
                    ($projectGroup,'MissumDomain',0,$now,'C:\Firma\MissumDomain','coding');
                UPDATE chat_sessions SET session_group_id=$projectGroup, coding_workspace_path='C:\Firma\MissumDomain' WHERE id=$project;
                INSERT INTO chat_sessions(id,title,created_at,updated_at,chat_mode,session_group_id,coding_workspace_path) VALUES
                    ($meeting,'Meeting',$now,$now,'claudemeetings',$meetingGroup,NULL),
                    ($company,'Missum Labs',$now,$now,'company',NULL,'C:\Firma\MissumLabs');
                INSERT INTO chat_messages(id,session_id,role,content,status,created_at,updated_at)
                VALUES($message,$company,'user','Ziel','completed',$now,$now);
                PRAGMA ignore_check_constraints=OFF;
                """;
            command.Parameters.AddWithValue("$project", project.Id.ToString("D"));
            command.Parameters.AddWithValue("$projectGroup", projectGroup.ToString("D"));
            command.Parameters.AddWithValue("$meetingGroup", meetingGroup.ToString("D"));
            command.Parameters.AddWithValue("$meeting", meeting.ToString("D"));
            command.Parameters.AddWithValue("$company", company.ToString("D"));
            command.Parameters.AddWithValue("$message", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteDatabase(new MissumInfrastructureOptions { DataDirectory = environment.Directory }, NullLogger<SqliteDatabase>.Instance);
        await reopened.InitializeAsync();
        var restored = new SqliteChatRepository(reopened);
        var remaining = (await restored.ListSessionsAsync()).Select(static item => item.Id).ToArray();
        Assert.Contains(keep.Id, remaining);
        Assert.DoesNotContain(project.Id, remaining);
        Assert.DoesNotContain(meeting, remaining);
        Assert.DoesNotContain(company, remaining);
        Assert.Equal(keptMessage.Id, Assert.Single(await restored.ListMessagesAsync(keep.Id)).Id);
        Assert.DoesNotContain(await restored.ListSessionGroupsAsync(), item => item.Id == meetingGroup || item.Id == projectGroup);
        var cleanup = await restored.ListRemovedModeCleanupAsync();
        Assert.Equal(new[] { company, meeting, project.Id }.Order(), cleanup.Where(static item => item.Kind == "session")
            .Select(static item => item.SessionId!.Value).Order());
        Assert.Equal(["C:\\Firma\\MissumDomain", "C:\\Firma\\MissumLabs"], cleanup.Where(static item => item.Kind == "projectMemory")
            .Select(static item => item.WorkspacePath!).Order(StringComparer.Ordinal));
        Assert.Single(cleanup, static item => item.Kind == "meetingsFolder");
        await restored.CompleteRemovedModeCleanupAsync();
        Assert.Empty(await restored.ListRemovedModeCleanupAsync());
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = environment.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name LIKE 'compan%';";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT COUNT(*) FROM chat_messages WHERE session_id=$company;";
            command.Parameters.AddWithValue("$company", company.ToString("D"));
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
            // Neither mode can be stored again.
            command.CommandText = "INSERT INTO chat_sessions(id,title,created_at,updated_at,chat_mode) VALUES('x','x','t','t','claudemeetings');";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
        Assert.True(await reopened.CheckIntegrityAsync());
    }

    [Fact]
    public async Task SettingsThatOpenedMeetingsOrTheCompanyOpenCodexAndForgetTheMeetingDevices()
    {
        var directory = Directory.CreateTempSubdirectory("missum-settings-").FullName;
        try
        {
            var options = new MissumInfrastructureOptions { DataDirectory = directory };
            var path = Path.Combine(directory, options.SettingsFileName);
            await File.WriteAllTextAsync(path,
                """{"selectedChatMode":"claudeMeetings","activeClaudeMeetingsSessionId":"06a685a2-fbac-4780-9b4e-25e5b9228bb5","activeCompanySessionId":"79c23bae-0d81-453b-8862-761f70daeb38","meetingDisplayName":"Name","meetingCameraDeviceId":null,"meetingMicrophoneDevice":"-1","language":"en"}""",
                Encoding.UTF8);
            using (var store = new JsonSettingsStore(options))
            {
                var settings = await store.LoadAsync();
                Assert.Equal(ChatMode.Coding, settings.SelectedChatMode);
                Assert.Equal("en", settings.Language);
            }
            var stored = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("meeting", stored, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("company", stored, StringComparison.OrdinalIgnoreCase);

            await File.WriteAllTextAsync(path, """{"selectedChatMode":"company"}""", Encoding.UTF8);
            using var again = new JsonSettingsStore(options);
            Assert.Equal(ChatMode.Coding, (await again.LoadAsync()).SelectedChatMode);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task AnalysedImagesGetTheirSourceNameInsteadOfOriginalPng()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Plots", ChatMode.Coding);
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Analyse", MessageStatus.Completed);
        var ids = Enumerable.Range(0, 4).Select(static _ => Guid.NewGuid().ToString("D")).ToArray();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = environment.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // A media.analyze step that reports the upload name, one that only knows its upload (image.input has the
            // path), a stored preview, and an image without any source.
            command.CommandText = """
                DELETE FROM schema_migrations WHERE version=67;
                INSERT INTO chat_tool_steps(message_id,step_id,ordinal,tool_name,header_json,step_json) VALUES
                  ($message,'input-1',0,'image.input','{}',json_object('inputJson','{"operation":"file","path":"plots/b.png"}','outputJson','{"uploadId":"upload-b","sourcePath":"C:\\P\\plots\\hypothesen.png"}')),
                  ($message,'media-a',1,'media.analyze','{}',json_object('outputJson','{"kind":"image","primaryUpload":{"fileName":"szene-lichtschalter.png"}}')),
                  ($message,'media-b',2,'media.analyze','{}',json_object('inputJson','{"uploadId":"upload-b"}','outputJson','{"kind":"image"}')),
                  ($message,'media-c',3,'media.analyze','{}',json_object('outputJson','{"kind":"image"}'));
                INSERT INTO binary_objects(id,sha256,length,content_type,chunk_count,created_at) VALUES($blob,$sha,1,'image/png',0,$now);
                INSERT INTO chat_artifacts(id,message_id,blob_id,server_artifact_id,file_name,content_type,sha256,length,provider,metadata_json,step_id,created_at) VALUES
                  ($a,$message,$blob,'server-a','original.png','image/png',$sha,1,'t','{"role":"original","sourceUploadId":"upload-a"}','media-a',$now),
                  ($b,$message,$blob,'server-b','original.png','image/png',$sha,1,'t','{"role":"original","sourceUploadId":"upload-b"}','media-b',$now),
                  ($c,$message,$blob,'server-c','thumbnail.jpg','image/jpeg',$sha,1,'t','{"role":"thumbnail","sourceUploadId":"upload-b"}','media-b',$now),
                  ($d,$message,$blob,'server-d','original.png','image/png',$sha,1,'t','{"role":"original","sourceUploadId":"upload-x"}','media-c',$now);
                """;
            command.Parameters.AddWithValue("$message", message.Id.ToString("D"));
            command.Parameters.AddWithValue("$blob", "blob-" + Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$sha", new string('a', 64));
            command.Parameters.AddWithValue("$a", ids[0]);
            command.Parameters.AddWithValue("$b", ids[1]);
            command.Parameters.AddWithValue("$c", ids[2]);
            command.Parameters.AddWithValue("$d", ids[3]);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteDatabase(new MissumInfrastructureOptions { DataDirectory = environment.Directory }, NullLogger<SqliteDatabase>.Instance);
        await reopened.InitializeAsync();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = environment.DatabasePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            async Task<string> NameAsync(string id)
            {
                await using var read = connection.CreateCommand();
                read.CommandText = "SELECT file_name FROM chat_artifacts WHERE id=$id;";
                read.Parameters.AddWithValue("$id", id);
                return (string)(await read.ExecuteScalarAsync())!;
            }
            Assert.Equal("szene-lichtschalter.png", await NameAsync(ids[0]));
            Assert.Equal("hypothesen.png", await NameAsync(ids[1]));
            Assert.Equal("hypothesen-vorschau.jpg", await NameAsync(ids[2]));
            Assert.Equal("original.png", await NameAsync(ids[3]));
        }
        Assert.True(await reopened.CheckIntegrityAsync());
    }

    [Fact]
    public async Task TheThreeAnalysisEntriesBecomeOneToolWithoutLosingSelectionsOrPhrases()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Medien", ChatMode.Coding);
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Analyse", MessageStatus.Completed);
        var now = DateTimeOffset.UtcNow;
        var run = await environment.Get<IMissumAiRunRepository>().BeginAttemptAsync(new(Guid.NewGuid(), session.Id, message.Id, PromptTriggerAction.Coding,
            "key", null, 0, "completed", null, null, now, now));
        var source = new SqliteConnectionStringBuilder { DataSource = environment.DatabasePath, Pooling = false }.ToString();
        await using (var connection = new SqliteConnection(source))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM schema_migrations WHERE version=72;
                UPDATE prompt_triggers SET extension_action_id='builtin.media/image-analysis',action='imageAnalysis' WHERE phrase='Bild analysieren';
                UPDATE prompt_triggers SET extension_action_id='builtin.media/video-analysis',action='videoAnalysis' WHERE phrase='Video analysieren';
                INSERT INTO prompt_triggers(id,extension_action_id,action,phrase,description,match_mode,is_enabled,priority,revision,created_at,updated_at) VALUES
                  ('own-1','builtin.media/image-analysis','imageAnalysis','Schau mal','','prefix',1,5,1,$now,$now),
                  ('own-2','builtin.media/audio-analysis','audioAnalysis','schau mal','','prefix',1,9,1,$now,$now);
                UPDATE chat_sessions SET persistent_extension_action_id='builtin.media/image-analysis',
                  tool_selection='builtin.media/image-analysis;builtin.web/web-search;builtin.media/audio-analysis' WHERE id=$session;
                UPDATE missum_ai_runs SET action='videoAnalysis',extension_action_id='builtin.media/video-analysis',
                  additional_action_ids='builtin.media/audio-analysis;builtin.computer/use' WHERE id=$run;
                """;
            command.Parameters.AddWithValue("$now", now.ToString("O"));
            command.Parameters.AddWithValue("$session", session.Id.ToString("D"));
            command.Parameters.AddWithValue("$run", run.Id.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteDatabase(new MissumInfrastructureOptions { DataDirectory = environment.Directory }, NullLogger<SqliteDatabase>.Instance);
        await reopened.InitializeAsync();

        Assert.Equal([BuiltInActionIds.MediaAnalysis, BuiltInActionIds.WebSearch], (await chats.GetSessionAsync(session.Id))!.SelectedActionIds);
        await using (var connection = new SqliteConnection(source))
        {
            await connection.OpenAsync();
            async Task<string> TextAsync(string sql)
            {
                await using var read = connection.CreateCommand();
                read.CommandText = sql;
                return (string)(await read.ExecuteScalarAsync())!;
            }
            Assert.Equal("builtin.media/analyze;builtin.web/web-search", await TextAsync("SELECT tool_selection FROM chat_sessions;"));
            Assert.Equal("mediaAnalysis|builtin.media/analyze|builtin.media/analyze;builtin.computer/use",
                await TextAsync("SELECT action||'|'||extension_action_id||'|'||additional_action_ids FROM missum_ai_runs;"));
            Assert.Equal("own-2", await TextAsync("SELECT group_concat(id) FROM prompt_triggers WHERE phrase='schau mal' COLLATE NOCASE;"));
            Assert.Equal("Audio analysieren,Bild analysieren,Video analysieren,schau mal", await TextAsync(
                "SELECT group_concat(phrase) FROM (SELECT phrase FROM prompt_triggers WHERE extension_action_id='builtin.media/analyze' AND action='mediaAnalysis' ORDER BY phrase);"));
        }
        Assert.True(await reopened.CheckIntegrityAsync());
    }
}
