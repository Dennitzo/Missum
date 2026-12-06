using System.Text.Json;
using Missum.Core.Company;

namespace Missum.Tests;

public sealed class CompanyPolicyTests
{
    private const string Website = @"C:\Firma\Webseite";
    private const string Research = @"C:\Firma\Forschung";
    private const string Missum = @"C:\Code\Missum";
    private static readonly CompanyArea WebsiteArea = new("BER-0001", "Webseite", Website, "voll", "codex");
    private static readonly CompanyArea ResearchArea = new("BER-0002", "Forschung", Research, "lesen", "science");

    private static CompanyPolicyContext Task(CompanyArea area, bool unattended = true) =>
        new(false, area, [WebsiteArea, ResearchArea], Missum, unattended, @"C:\Akte\missum-labs");

    private static readonly CompanyPolicyContext Management = new(true, null, [WebsiteArea, ResearchArea], Missum, true, @"C:\Akte\missum-labs");
    private static readonly CompanyPolicyContext OwnerInManagement = new(true, null, [WebsiteArea, ResearchArea], Missum, false, @"C:\Akte\missum-labs");

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void ManagementNeverWritesFilesOrStartsPrograms()
    {
        Assert.NotNull(CompanyPolicy.Check(Management, "coding.write", Args("""{"path":"a.txt","content":"x"}"""), Website));
        Assert.NotNull(CompanyPolicy.Check(Management, "coding.command", Args("""{"executable":"node","arguments":[]}"""), Website));
        Assert.Null(CompanyPolicy.Check(Management, "coding.read", Args("""{"path":"README.md"}"""), Website));
        Assert.Null(CompanyPolicy.Check(Management, "company.task", Args("""{"aktion":"anlegen"}"""), Website));
    }

    [Fact]
    public void TaskRunsWriteOnlyInTheirAreaAndNeverIntoMissum()
    {
        var context = Task(WebsiteArea);
        Assert.Null(CompanyPolicy.Check(context, "coding.write", Args("""{"path":"content/artikel/x/body.de.md","content":"x"}"""), Website));
        Assert.Contains("zugewiesenen Bereich", CompanyPolicy.Check(context, "coding.write", Args("""{"path":"C:\\Firma\\Forschung\\x.md","content":"x"}"""), Website));
        Assert.Contains("nur lesbar", CompanyPolicy.Check(context, "coding.edit", Args("""{"path":"C:\\Code\\Missum\\README.md","oldText":"a","newText":"b"}"""), Website));
        Assert.Contains("nur lesbar", CompanyPolicy.Check(Task(ResearchArea), "coding.write", Args("""{"path":"x.md","content":"x"}"""), Research));
        Assert.Null(CompanyPolicy.Check(context, "coding.read", Args("""{"path":"C:\\Code\\Missum\\README.md"}"""), Website));
    }

    [Fact]
    public void SecretsAndUnregisteredFoldersAreNeverRead()
    {
        var context = Task(WebsiteArea);
        Assert.Contains("gesperrt", CompanyPolicy.Check(context, "coding.read", Args("""{"path":"_research/cdp-profile-9341/Default/Cookies"}"""), Website));
        Assert.Contains("gesperrt", CompanyPolicy.Check(context, "coding.read", Args("""{"path":"C:\\Users\\AMD\\.ssh\\id_rsa"}"""), Website));
        Assert.Contains("registrierten Bereiche", CompanyPolicy.Check(context, "coding.read", Args("""{"path":"C:\\Users\\AMD\\Documents\\privat.txt"}"""), Website));
        Assert.Contains("Firmenakte", CompanyPolicy.Check(context, "coding.read", Args("""{"path":"C:\\Akte\\missum-labs\\firmenakte.db"}"""), Website));
    }

    [Fact]
    public void UnattendedRunsGetNoShellNoPushAndNoNetworkCommands()
    {
        var context = Task(WebsiteArea);
        Assert.NotNull(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"powershell","arguments":["-c","dir"]}"""), Website));
        Assert.Contains("lesend", CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"git","arguments":["push","origin","main"]}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"git","arguments":["status"]}"""), Website));
        Assert.Contains("Netzwerk", CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"node","arguments":["fetch.mjs","https://example.org"]}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"node","arguments":["tools/gen-art.mjs"]}"""), Website));
        Assert.NotNull(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"node","arguments":["x.mjs"],"workingDirectory":"C:\\Code\\Missum"}"""), Website));
    }

    [Fact]
    public void TheOwnerWorksInManagementSessionsLikeInCodex()
    {
        Assert.Null(CompanyPolicy.Check(OwnerInManagement, "coding.write", Args("""{"path":"dokumente/plan.md","content":"x"}"""), @"C:\Firma"));
        Assert.Null(CompanyPolicy.Check(OwnerInManagement, "coding.command", Args("""{"executable":"powershell","arguments":["-c","dir"]}"""), @"C:\Firma"));
        Assert.Null(CompanyPolicy.Check(OwnerInManagement, "computer.observe", Args("{}"), @"C:\Firma"));
        Assert.Null(CompanyPolicy.Check(OwnerInManagement, "browser.use", Args("""{"task":"x"}"""), @"C:\Firma"));
        Assert.Null(CompanyPolicy.Check(OwnerInManagement, "image.input", Args("""{"operation":"capture"}"""), @"C:\Firma"));
        Assert.Contains("nur lesbar", CompanyPolicy.Check(OwnerInManagement, "coding.write", Args("""{"path":"C:/Code/Missum/x.cs","content":"x"}"""), @"C:\Firma"));
        Assert.Contains("Firmenakte", CompanyPolicy.Check(OwnerInManagement, "coding.read", Args("""{"path":"C:/Akte/missum-labs/firmenakte.db"}"""), @"C:\Firma"));
        Assert.NotNull(CompanyPolicy.Check(OwnerInManagement, "selfImprovement.apply", Args("{}"), @"C:\Firma"));
        Assert.Contains("nur lesbar", CompanyPolicy.Check(OwnerInManagement, "coding.write", Args("""{"path":"C:/Firma/Forschung/x.md","content":"x"}"""), @"C:\Firma"));
    }

    [Theory]
    [InlineData("memory.notes")]
    [InlineData("computer.act")]
    [InlineData("browser.use")]
    [InlineData("selfImprovement.apply")]
    [InlineData("blender.edit")]
    public void ToolsOutsideTheCompanyMandateAreRefused(string tool) =>
        Assert.NotNull(CompanyPolicy.Check(Task(WebsiteArea), tool, Args("{}"), Website));

    [Fact]
    public void RulesTheOwnerCanLiftAskForPermissionAndPassAfterHisYes()
    {
        var python = Args("""{"executable":"python","arguments":["-c","print(1)"]}""");
        Assert.Equal("inline-code", CompanyPolicy.Evaluate(Task(WebsiteArea), "coding.command", python, Website)?.Permission);
        Assert.Null(CompanyPolicy.Evaluate(Task(WebsiteArea) with { Grants = ["inline-code"] }, "coding.command", python, Website));

        var outside = Args("""{"path":"C:\\Users\\AMD\\Documents\\GitHub\\Notizen\\a.md"}""");
        Assert.Equal(@"lesen:C:\Users\AMD\Documents\GitHub\Notizen", CompanyPolicy.Evaluate(Task(WebsiteArea), "coding.read", outside, Website)?.Permission);
        Assert.Null(CompanyPolicy.Evaluate(Task(WebsiteArea) with { Grants = [@"lesen:C:\Users\AMD\Documents\GitHub"] }, "coding.read", outside, Website));
        Assert.Equal("programm:powershell", CompanyPolicy.Evaluate(Task(WebsiteArea), "coding.command", Args("""{"executable":"powershell","arguments":["-c","dir"]}"""), Website)?.Permission);

        // Fixed lines on levels 0 and 1: secrets and Missum.
        var secret = CompanyPolicy.Evaluate(Task(WebsiteArea), "coding.read", Args("""{"path":"C:\\Users\\AMD\\.ssh\\id_rsa"}"""), Website);
        Assert.NotNull(secret);
        Assert.Null(secret.Permission);
        var missum = CompanyPolicy.Evaluate(Task(WebsiteArea), "coding.edit", Args("""{"path":"C:\\Code\\Missum\\README.md","oldText":"a","newText":"b"}"""), Website);
        Assert.NotNull(missum);
        Assert.Null(missum.Permission);
    }

    [Fact]
    public void AtAutonomyLevelTwoOnlyMissumStaysLocked()
    {
        var context = Task(WebsiteArea) with { Autonomy = 2 };
        Assert.Null(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"python","arguments":["-c","print(1)"]}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"powershell","arguments":["-c","dir"]}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"git","arguments":["push","origin","main"]}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.write", Args("""{"path":"C:\\Firma\\Forschung\\x.md","content":"x"}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "coding.read", Args("""{"path":"C:\\Users\\AMD\\Documents\\privat.txt"}"""), Website));
        Assert.Null(CompanyPolicy.Check(context, "computer.act", Args("{}"), Website));
        Assert.Null(CompanyPolicy.Check(Management with { Autonomy = 2 }, "coding.write", Args("""{"path":"a.txt","content":"x"}"""), Website));
        Assert.Contains("Missum", CompanyPolicy.Check(context, "coding.write", Args("""{"path":"C:\\Code\\Missum\\x.cs","content":"x"}"""), Website));
        Assert.Contains("Missum", CompanyPolicy.Check(context, "coding.command", Args("""{"executable":"git","arguments":["commit"],"workingDirectory":"C:\\Code\\Missum"}"""), Website));
        Assert.NotNull(CompanyPolicy.Check(context, "selfimprovement.apply", Args("{}"), Website));
    }
}
