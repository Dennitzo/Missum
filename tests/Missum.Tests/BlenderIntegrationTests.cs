using System.Text.Json;
using System.Text.Json.Serialization;
using Missum.App.Services;
using Missum.Core.Extensions;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>
/// The Blender package is the reference case for two catalogue features: a package that declares
/// its own menu group and one action that unlocks several model tools for the same coding run.
/// Both are checked against the manifest that actually ships.
/// </summary>
public sealed class BlenderIntegrationTests
{
    private const string BlenderActionId = "com.missum.blender/edit";

    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    private static readonly string[] ExpectedTools =
    [
        "blender.status",
        "blender.scene.read",
        "blender.scene.edit",
        "blender.view.capture",
        "blender.skill",
        "blender.custom.run",
    ];

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void BlenderReviewRequiresARealAnalysisOfTheCurrentCapture(
        bool hasAnalysis, bool exactImage, bool currentOperation, bool accepted)
    {
        const string imageHash = "7871b8af2781b51837e046f95b05a2a14fdd1341f481d6389c28c9d1849482a5";
        var now = DateTimeOffset.UtcNow;
        var arguments = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "move-sphere", analyzedSha256 = imageHash },
        });
        var steps = new List<AssistantToolStep>
        {
            new("capture", "blender.view.capture", "completed", StartedAt: now,
                OutputJson: JsonSerializer.Serialize(new { operationId = currentOperation ? "move-sphere" : "older-edit", sha256 = imageHash })),
        };
        if (hasAnalysis)
        {
            steps.Add(new("vision", "media.analyze", "completed", StartedAt: now.AddSeconds(1),
                OutputJson: JsonSerializer.Serialize(new
                {
                    analysis = "Die blaue Kugel ist sichtbar.",
                    primaryUpload = new { sha256 = imageHash, exactRequestedUpload = exactImage },
                })));
        }
        Assert.Equal(accepted, MissumAiAssistantService.BlenderReviewHasVisionReceipt(arguments, steps, now));
    }

    [Fact]
    public void BlenderManifestIsValidAndPlacesTheActionInTheIntegrationGroup()
    {
        var manifest = ReadBlenderManifest();

        var validation = ExtensionManifestValidator.Validate(manifest);
        Assert.True(validation.IsValid, string.Join(" ", validation.Errors));

        var action = Assert.Single(manifest.Actions);
        Assert.Equal(BlenderActionId, action.ActionId);
        Assert.Equal("integrations", action.GroupId);
        Assert.Equal(ExtensionActionKind.SelectableTool, action.ActionKind);
        Assert.Equal(new[] { ExtensionChatMode.Coding }, action.SupportedChatModes);

        var group = Assert.Single(manifest.Groups ?? []);
        Assert.Equal("integrations", group.GroupId);
        Assert.Equal("Programmintegrationen", group.Label);
        Assert.Equal(60, group.GroupOrder);

        Assert.Equal(ExpectedTools, manifest.Tools.Select(tool => tool.ModelToolName).ToArray());
        Assert.All(manifest.Tools, tool => Assert.Equal(BlenderActionId, tool.ActionId));

        var entrypoint = Assert.Single(manifest.Entrypoints, candidate => candidate.Kind == ExtensionEntrypointKind.Desktop);
        Assert.Equal("adapter/Missum.BlenderAdapter.exe", entrypoint.Path);
    }

    [Fact]
    public void SkillBridgeShipsTheVendoredSkillsWithLicenseAndKeepsItsLimits()
    {
        var root = FindRepositoryRoot();
        var runtime = Path.Combine(root, "extensions", "blender", "runtime");
        var skills = Path.Combine(runtime, "skills");
        Assert.True(File.Exists(Path.Combine(skills, "LICENSE")), "MIT-Lizenz der blender-skills fehlt.");
        Assert.Contains("EL4CTEO/blender-skills", File.ReadAllText(Path.Combine(skills, "UPSTREAM.md")), StringComparison.Ordinal);
        Assert.Equal(28, Directory.GetDirectories(skills).Count(static dir => File.Exists(Path.Combine(dir, "SKILL.md"))));
        // Der Host-Starter startet Prozesse und bleibt draußen; batch_process liegt bei, läuft aber nicht.
        Assert.Empty(Directory.GetFiles(skills, "run_in_blender.py", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(runtime, "__pycache__", SearchOption.AllDirectories));
        var bridge = File.ReadAllText(Path.Combine(runtime, "skill_bridge.py"));
        foreach (var phrase in new[] { "\"batch_process\"", "blender.skill_argument_unknown", "blender.skill_path_outside",
                     "undo_push", "dont_write_bytecode", "PYTHONDONTWRITEBYTECODE", "\"skill.run\"" })
            Assert.Contains(phrase, bridge, StringComparison.Ordinal);
        // Das Paket enthält die Brücke samt Skills; Aufnahmen liegen im Projektordner, nicht in %TEMP%.
        var package = File.ReadAllText(Path.Combine(root, "windows", "package-blender-integration.ps1"));
        Assert.Contains("skill_bridge.py", package, StringComparison.Ordinal);
        Assert.Contains("skills", package, StringComparison.Ordinal);
        var bootstrap = File.ReadAllText(Path.Combine(runtime, "bootstrap.py"));
        Assert.Contains("WORKSPACE / \"Captures\" / \"Blender\"", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("gettempdir", bootstrap, StringComparison.Ordinal);
        var store = File.ReadAllText(Path.Combine(root, "src", "Missum.BlenderAdapter", "IntegrationStateStore.cs"));
        Assert.Contains("\"Captures\", \"Blender\"", store, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blender")]
    [InlineData("unreal")]
    public void ToolSchemasNeverMixDeclaredPropertiesWithFreeOnes(string extension)
    {
        // llama.cpp lässt in Werkzeugaufrufen bekannte Schlüssel nur in Schema-Reihenfolge zu. Weicht das Modell
        // ab und sind freie Schlüssel erlaubt, schreibt es "name " statt "name"; der Wert geht verloren, und im
        // E2E-Lauf B1 lief die Erzeugung eines solchen Aufrufs über 58.000 Token weiter. Ein Schema hat deshalb
        // entweder freie Schlüssel (dann nur Pflichtfelder wie op deklariert) oder keine.
        var path = Path.Combine(FindRepositoryRoot(), "extensions", extension, "manifest", "extension.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var offenders = new List<string>();
        void Walk(JsonElement node, string where)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                if (node.TryGetProperty("additionalProperties", out var free) && free.ValueKind == JsonValueKind.True
                    && node.TryGetProperty("properties", out var declared))
                {
                    var required = node.TryGetProperty("required", out var list)
                        ? list.EnumerateArray().Select(static item => item.GetString()).ToHashSet() : [];
                    var optional = declared.EnumerateObject().Count(property => !required.Contains(property.Name));
                    if (optional > 0) offenders.Add($"{where} ({optional} optionale Eigenschaften)");
                }
                foreach (var property in node.EnumerateObject()) Walk(property.Value, where + "/" + property.Name);
            }
            else if (node.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in node.EnumerateArray()) Walk(item, $"{where}[{index++}]");
            }
        }
        foreach (var tool in document.RootElement.GetProperty("tools").EnumerateArray())
            Walk(tool.GetProperty("inputSchema"), tool.GetProperty("modelToolName").GetString()!);
        Assert.Empty(offenders);
    }

    [Fact]
    public void ReadingQaAndExportDoNotInvalidateABlenderCapture()
    {
        const string hash = "7871b8af2781b51837e046f95b05a2a14fdd1341f481d6389c28c9d1849482a5";
        var now = DateTimeOffset.UtcNow;
        var arguments = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "capture-1", analyzedSha256 = hash, summary = "ok" },
        });
        AssistantToolStep Step(string id, string tool, int second, object input, object? output = null) =>
            new(id, tool, "completed", StartedAt: now.AddSeconds(second), InputJson: JsonSerializer.Serialize(input),
                OutputJson: output is null ? null : JsonSerializer.Serialize(output));
        var steps = new List<AssistantToolStep>
        {
            Step("capture", "blender.view.capture", 0, new { view = "review" }, new { operationId = "capture-1", sha256 = hash }),
            Step("analysis", "media.analyze", 1, new { }, new
            {
                analysis = "Kiste ohne lose Teile.",
                primaryUpload = new { sha256 = hash, exactRequestedUpload = true },
            }),
            Step("qa", "blender.skill", 2, new { operation = "run", skill = "asset-qa", script = "qa_check" }, new { changedScene = false }),
            Step("guide", "blender.skill", 3, new { operation = "guide", skill = "pbr-materials" }),
            Step("export", "blender.scene.edit", 4, new { operations = new[] { new { op = "project.export" } } }),
        };
        Assert.True(MissumAiAssistantService.BlenderReviewHasVisionReceipt(arguments, steps, now));

        steps.Add(Step("uv", "blender.skill", 5, new { operation = "run", skill = "retopology-uv", script = "uv_pack" },
            new { changedScene = true }));
        Assert.Contains("blender.skill", MissumAiAssistantService.BlenderReviewReceiptProblem(arguments, steps, now),
            StringComparison.Ordinal);
    }

    [Fact]
    public void BlenderRuntimeSavesWithoutLeavingBackupFilesBehind()
    {
        var runtime = Path.Combine(FindRepositoryRoot(), "extensions", "blender", "runtime");
        var source = File.ReadAllText(Path.Combine(runtime, "scene_ops.py"));

        // Saving must switch Blender's backup off and restore the previous value afterwards,
        // otherwise every save leaves another .blend1 file next to the project.
        Assert.Contains("save_version", source, StringComparison.Ordinal);
        Assert.Contains("preferences.filepaths", source, StringComparison.Ordinal);
        Assert.Contains("previous_versions", source, StringComparison.Ordinal);
        Assert.Contains("project.saveAs", source, StringComparison.Ordinal);
    }

    [Fact]
    public void CatalogUnlocksEveryBlenderToolForTheSelectedAction()
    {
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        catalog.Register(ReadBlenderManifest());

        Assert.True(catalog.TryGetTools(BlenderActionId, out var tools));
        Assert.Equal(ExpectedTools, tools!.Select(tool => tool.ModelToolName).ToArray());

        // Integrations written against one tool per action keep working: the legacy lookup
        // answers with the first tool of the selected action.
        Assert.True(catalog.TryGetTool(BlenderActionId, out var first));
        Assert.Equal(ExpectedTools[0], first!.ModelToolName);

        Assert.True(catalog.TryGetToolByModelName("blender.view.capture", out var capture));
        Assert.Equal(BlenderActionId, capture!.ActionId);
    }

    [Fact]
    public void BlenderActionAppearsOnlyInCodingModeUnderTheIntegrationGroup()
    {
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        catalog.Register(ReadBlenderManifest());

        var codingAction = Assert.Single(
            catalog.GetActions(ExtensionChatMode.Coding), action => action.ActionId == BlenderActionId);
        Assert.Equal("integrations", codingAction.GroupId);

        Assert.DoesNotContain(catalog.GetActions(ExtensionChatMode.General), action => action.ActionId == BlenderActionId);
        Assert.DoesNotContain(
            catalog.GetActions(ExtensionChatMode.ClaudeScience), action => action.ActionId == BlenderActionId);

        var groups = catalog.GetGroups();
        var integration = Assert.Single(groups, group => group.GroupId == "integrations");
        Assert.Equal("Programmintegrationen", integration.Label);
        Assert.Equal(groups.Max(static group => group.GroupOrder), integration.GroupOrder);
        Assert.Equal(
            groups.OrderBy(static group => group.GroupOrder)
                .ThenBy(static group => group.GroupId, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.GroupId),
            groups.Select(static group => group.GroupId));
    }

    [Fact]
    public void ManifestValidatorAcceptsSeveralToolsPerActionAndRefusesTooMany()
    {
        var manifest = ReadBlenderManifest();

        var three = WithToolCount(manifest, 3);
        var threeResult = ExtensionManifestValidator.Validate(three);
        Assert.True(threeResult.IsValid, string.Join(" ", threeResult.Errors));

        var tooMany = WithToolCount(manifest, ExtensionManifestValidator.MaximumToolsPerAction + 1);
        var result = ExtensionManifestValidator.Validate(tooMany);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("mehr als", StringComparison.Ordinal));
    }

    private static ExtensionManifest WithToolCount(ExtensionManifest manifest, int count)
    {
        var tools = new ExtensionToolDescriptor[count];
        for (var index = 0; index < count; index++)
        {
            var source = manifest.Tools[index % manifest.Tools.Length];
            tools[index] = index < manifest.Tools.Length
                ? source
                : source with { ModelToolName = $"blender.additional.{index}" };
        }

        return manifest with { Tools = tools };
    }

    internal static ExtensionManifest ReadBlenderManifest()
    {
        var path = Path.Combine(FindRepositoryRoot(), "extensions", "blender", "manifest", "extension.json");
        var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(path), ManifestJson);
        return manifest ?? throw new InvalidDataException($"Das Blender-Manifest wurde nicht gelesen: {path}");
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Missum.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Das Missum-Repository wurde aus dem Testausgabeverzeichnis nicht gefunden.");
    }
}
