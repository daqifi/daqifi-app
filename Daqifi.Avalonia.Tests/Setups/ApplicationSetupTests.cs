using Daqifi.Setups;
using Xunit;

namespace Daqifi.Avalonia.Tests.Setups;

public sealed class ApplicationSetupTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "setups-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) { Directory.Delete(_folder, recursive: true); }
    }

    private static string File(string body, string head = "\"format\": \"daqifi-setup\", \"version\": 1, \"name\": \"Tank\", \"rate\": 10,") =>
        $"{{ {head} {body} }}";

    private const string Input = "\"inputs\": [{ \"terminal\": \"AI0\", \"name\": \"Level\" }]";

    [Fact]
    public void TheSetupsOfTheApp_CanBeRead_AndSayThatNobodyBuiltThem()
    {
        Assert.Equal(["Freezer monitor", "Thermocouple logger", "Water flow meter", "Vibration monitor"], SetupLibrary.BuiltIn.Select(e => e.Setup.Name));
        Assert.All(SetupLibrary.BuiltIn, e =>
        {
            Assert.True(e.Setup.IsStartingPoint);
            Assert.False(e.IsOwn);
            Assert.NotEmpty(e.Setup.Wiring);
        });
    }

    [Fact]
    public void AFile_CanLeaveOutWhatItDoesNotNeed()
    {
        var setup = ApplicationSetup.Read(File(Input + ", \"somethingNew\": { \"a\": 1 }"), out var problem);
        Assert.Equal(string.Empty, problem);
        Assert.Empty(setup!.Alarms);
        Assert.Empty(setup.Math);
        Assert.False(setup.IsStartingPoint);
        Assert.Equal(string.Empty, setup.Inputs[0].Unit);
    }

    [Fact]
    public void WhatTheAppWrites_ItReads()
    {
        foreach (var entry in SetupLibrary.BuiltIn)
        {
            var text = entry.Setup.Write();
            Assert.Equal(text, ApplicationSetup.Read(text, out _)!.Write());
        }

        Assert.Contains("\"°C\"", SetupLibrary.BuiltIn[0].Setup.Write());
    }

    [Theory]
    [InlineData("hello", "not a setup")]
    [InlineData("null", "not a setup")]
    [InlineData("[]", "not a setup")]
    [InlineData("{}", "not a DAQiFi setup")]
    [InlineData("{ \"format\": \"daqifi-setup\", \"version\": 2 }", "newer DAQiFi app")]
    [InlineData("{ \"format\": \"daqifi-setup\", \"version\": 1, \"name\": \" \", \"rate\": 1 }", "no name")]
    [InlineData("{ \"format\": \"daqifi-setup\", \"version\": 1, \"name\": \"A\\u0001\", \"rate\": 1 }", "no name")]
    [InlineData("{ \"format\": \"daqifi-setup\", \"version\": 1, \"name\": \"A\", \"rate\": 0 }", "sample rate")]
    public void AnotherFile_IsRefused(string text, string reason) => AssertRefused(text, reason);

    [Theory]
    [InlineData("\"inputs\": []", "no input")]
    [InlineData("\"inputs\": null", "missing")]
    [InlineData("\"inputs\": [null]", "missing")]
    [InlineData("\"inputs\": [{ \"terminal\": \"AO0\", \"name\": \"Out\" }]", "does not know the input \"AO0\"")]
    [InlineData("\"inputs\": [{ \"terminal\": null, \"name\": \"Out\" }]", "does not know the input")]
    [InlineData("\"inputs\": [{ \"terminal\": \"AI0\", \"name\": null }]", "no name")]
    [InlineData("\"inputs\": [{ \"terminal\": \"AI0\", \"name\": \"A\" }, { \"terminal\": \"AI0\", \"name\": \"B\" }]", "two times")]
    [InlineData("\"inputs\": [{ \"terminal\": \"AI0\", \"name\": \"A\", \"scale\": \"x +\" }]", "cannot use the scale of AI0")]
    [InlineData("\"inputs\": [{ \"terminal\": \"DIO0\", \"name\": \"A\", \"scale\": \"x\" }]", "digital")]
    [InlineData(Input + ", \"alarms\": [{ \"input\": \"AI1\", \"kind\": \"above\", \"level\": 1 }]", "\"AI1\"")]
    [InlineData(Input + ", \"alarms\": [{ \"input\": \"AI0\", \"kind\": \"above\", \"level\": 1, \"back\": -1 }]", "level")]
    [InlineData(Input + ", \"alarms\": [{ \"input\": \"AI0\", \"kind\": 7, \"level\": 1 }]", "not above")]
    [InlineData(Input + ", \"alarms\": [{ \"input\": \"AI0\", \"kind\": \"above\", \"level\": 1e999 }]", "")]
    [InlineData(Input + ", \"math\": [{ \"name\": \"M\", \"formula\": \"AI3 * 2\" }]", "formula of M")]
    [InlineData(Input + ", \"math\": [{ \"name\": \"M\" }]", "formula of M")]
    [InlineData(Input + ", \"math\": [{ \"name\": \"Level\", \"formula\": \"AI0 * 2\" }]", "Two channels")]
    public void AWrongPart_IsRefused_WithItsPlace(string body, string reason) => AssertRefused(File(body), reason);

    [Fact]
    public async Task ALargeFile_IsNotRead()
    {
        using var stream = new MemoryStream(new byte[ApplicationSetup.LongestFile + 1]);
        var (setup, problem) = await SetupLibrary.ReadAsync(stream);
        Assert.Null(setup);
        Assert.Contains("too large", problem);
    }

    [Fact]
    public void TheLibrary_KeepsASetup_GivesASecondOneANumber_AndDeletesOnlyThat()
    {
        var library = new SetupLibrary(_folder);
        var setup = SetupLibrary.BuiltIn[0].Setup;
        var second = library.Add(setup, out _)!;
        var third = library.Add(setup, out _)!;
        Assert.Equal(["Freezer monitor (2)", "Freezer monitor (3)"], library.Own().Select(e => e.Setup.Name));

        System.IO.File.WriteAllText(Path.Combine(_folder, "broken.json"), "{");
        Assert.True(library.Delete(second));
        Assert.Equal(third.Path, Assert.Single(library.Own()).Path);
        Assert.True(System.IO.File.Exists(Path.Combine(_folder, "broken.json")));
    }

    private static void AssertRefused(string text, string reason)
    {
        Assert.Null(ApplicationSetup.Read(text, out var problem));
        Assert.NotEqual(string.Empty, problem);
        Assert.Contains(reason, problem);
    }
}
