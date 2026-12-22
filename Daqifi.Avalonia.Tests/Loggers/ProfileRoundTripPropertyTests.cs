using System.Globalization;
using System.Text;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The invariant: every profile the app can hold in memory survives a save and a reload.
/// </summary>
/// <remarks>
/// <para>
/// It did not. The writer put each channel name, device name, part number, MAC address and serial
/// number into the XML unchecked, and <c>XDocument.Save</c> throws <see cref="ArgumentException"/>
/// for a character XML 1.0 cannot carry: a control character such as U+0007, a lone surrogate such
/// as U+D800, or U+FFFE. The save caught that, logged it and returned <c>false</c>, so the whole
/// profile was not saved because of one character in one channel name. Only the profile name was
/// checked, in the Profiles pane. A channel name comes from the NAME box, which takes anything
/// the user pastes; device fields come from the board.
/// </para>
/// <para>
/// The generator is hand-rolled with a fixed seed, in the style of <c>MinMaxDownsamplerTests</c>:
/// no property-testing package, and a failure reproduces exactly. The names are arbitrary UTF-16,
/// weighted towards the characters that break XML or change on the way through it.
/// </para>
/// <para>
/// What a reload is allowed to change — each item is a property of XML or of the model, not a bug:
/// <list type="bullet">
/// <item><description>A character XML cannot hold is written as U+FFFD, the Unicode replacement
/// character (the fix). A valid surrogate pair, such as an emoji, is kept.</description></item>
/// <item><description><c>null</c> reads back as the empty string: the writer cannot tell the two
/// apart.</description></item>
/// <item><description>Every XML parser turns CR LF and a lone CR into LF.</description></item>
/// <item><description>A value of only spaces, tabs and line breaks reads back empty, because the
/// reader drops whitespace-only text.</description></item>
/// <item><description>Only active channels are saved, and a channel's serial number is read back
/// from its device. <see cref="Profile.IsProfileActive"/> is not saved at all.</description></item>
/// </list>
/// The second save of a reloaded profile must change nothing, so the name the user sees after the
/// first reload is the name they keep.
/// </para>
/// </remarks>
public sealed class ProfileRoundTripPropertyTests : IDisposable
{
    private const int Seed = 20261129;
    private const int Profiles = 150;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "profile-round-trip-" + Guid.NewGuid().ToString("N"));

    public ProfileRoundTripPropertyTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>Profile persistence is XML, not the database.</summary>
    private sealed class UnusedContextFactory : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            throw new InvalidOperationException("Profile persistence must not touch the database.");
    }

    private LoggingManager NewManager(string fileName) =>
        new(new UnusedContextFactory(), Path.Combine(_directory, fileName));

    [Fact]
    public void Every_random_profile_saves_and_reloads_with_only_the_documented_changes()
    {
        var random = new Random(Seed);
        var originals = Enumerable.Range(0, Profiles).Select(_ => RandomProfile(random)).ToList();

        var writer = NewManager("first.xml");
        for (var i = 0; i < originals.Count; i++)
        {
            Assert.True(writer.SubscribeProfile(originals[i]), $"seed {Seed}, profile {i} was not saved: {Describe(originals[i])}");
        }

        var reloaded = NewManager("first.xml").LoadProfilesFromXml().ToDictionary(p => p.ProfileId);
        Assert.Equal(originals.Count, reloaded.Count);
        foreach (var original in originals)
        {
            AssertSame(ExpectedAfterReload(original), reloaded[original.ProfileId]);
        }

        // Stable: saving what was read back, through the edit path this time, changes nothing.
        var second = NewManager("second.xml");
        foreach (var profile in reloaded.Values)
        {
            Assert.True(second.UpdateProfileInXml(profile), $"a reloaded profile was not saved again: {Describe(profile)}");
        }

        var reloadedTwice = NewManager("second.xml").LoadProfilesFromXml().ToDictionary(p => p.ProfileId);
        Assert.Equal(reloaded.Count, reloadedTwice.Count);
        foreach (var profile in reloaded.Values)
        {
            AssertSame(profile, reloadedTwice[profile.ProfileId]);
        }
    }

    public static TheoryData<string, int> FieldsAndCharacters()
    {
        var data = new TheoryData<string, int>();
        foreach (var field in new[] { "channel name", "device name", "part number", "MAC address", "serial number", "profile name" })
        {
            foreach (var character in new[] { 0x0007, 0xD800, 0xDC00, 0xFFFE, 0x0000 })
            {
                data.Add(field, character);
            }
        }
        return data;
    }

    /// <summary>
    /// The shortest counterexamples the random test found on <c>main</c>, for each field, so a
    /// failure here names the exact field and character.
    /// </summary>
    [Theory]
    [MemberData(nameof(FieldsAndCharacters))]
    public void One_character_that_XML_cannot_hold_does_not_stop_the_profile_saving(string field, int character)
    {
        var bad = ((char)character).ToString();
        var profile = new Profile
        {
            Name = "Bench",
            ProfileId = Guid.NewGuid(),
            CreatedOn = new DateTime(2026, 11, 29),
            Devices =
            [
                new ProfileDevice
                {
                    DeviceName = "Nyquist 1",
                    DevicePartName = "Nq1",
                    MacAddress = "00:11:22:33:44:55",
                    DeviceSerialNo = "SERIAL-A",
                    SamplingFrequency = 1000,
                    Channels = [new ProfileChannel { Name = "AI0", Type = "Analog", IsChannelActive = true, Index = 0 }],
                },
            ],
        };
        var device = profile.Devices[0];
        switch (field)
        {
            case "channel name": device.Channels[0].Name = "Temp" + bad; break;
            case "device name": device.DeviceName = "Nyquist" + bad; break;
            case "part number": device.DevicePartName = "Nq1" + bad; break;
            case "MAC address": device.MacAddress = "00:11" + bad; break;
            case "serial number": device.DeviceSerialNo = "SN" + bad; break;
            case "profile name": profile.Name = "Bench" + bad; break;
        }

        Assert.True(NewManager("one.xml").SubscribeProfile(profile), $"{field} with U+{character:X4} was not saved");
        AssertSame(ExpectedAfterReload(profile), Assert.Single(NewManager("one.xml").LoadProfilesFromXml()));
    }

    /// <summary>
    /// The replacement keeps the name readable: every other character stays where it was, and the
    /// bad one shows as U+FFFD rather than vanishing.
    /// </summary>
    [Fact]
    public void A_character_that_XML_cannot_hold_reads_back_as_the_replacement_character()
    {
        var profile = new Profile
        {
            Name = "Bench",
            ProfileId = Guid.NewGuid(),
            CreatedOn = new DateTime(2026, 11, 29),
            Devices =
            [
                new ProfileDevice
                {
                    DeviceName = "Nq1",
                    Channels = [new ProfileChannel { Name = "Temp\u0007 \uD83C\uDF21 \uD800!", Type = "Analog", IsChannelActive = true }],
                },
            ],
        };

        Assert.True(NewManager("replacement.xml").SubscribeProfile(profile));

        var channel = Assert.Single(Assert.Single(Assert.Single(NewManager("replacement.xml").LoadProfilesFromXml()).Devices).Channels);
        Assert.Equal("Temp\uFFFD \uD83C\uDF21 \uFFFD!", channel.Name);
    }

    #region The generator

    // Weighted towards what breaks XML or changes on the way through it. Each entry is a fragment;
    // a name is several fragments end to end, so a lone surrogate can land next to anything.
    private static readonly string[] Fragments =
    [
        "Temp", "AI3", "Temp (AI3)", "Nyquist 1", "a", "Z", "0",
        "<", ">", "&", "\"", "'", "]]>", "&amp;", "<!--", "<![CDATA[",
        " ", "  ", "\t", "\n", "\r", "\r\n", "\u00A0", "\u2028", "\u3000",
        "\0", "\u0001", "\u0007", "\u0008", "\u000B", "\u000C", "\u001B", "\u001F", "\u007F", "\u0085",
        "\uD800", "\uDBFF", "\uDC00", "\uDFFF", "\uDC00\uD800",
        "\uD83C\uDF21", "\uD83D\uDE00", "\uFFFD", "\uFFFE", "\uFFFF", "\uFEFF", "\u0301", "\u202E", "\u6E29\u5EA6", "\u03A9",
    ];

    private static string? RandomName(Random random)
    {
        switch (random.Next(20))
        {
            case 0: return null;
            case 1: return string.Empty;
            case 2: return new string(' ', random.Next(1, 4)) + (random.Next(2) == 0 ? "\t" : "\n");   // whitespace only
            case 3: return RandomChars(random, random.Next(1000, 5000));                                 // very long
            case 4: return RandomChars(random, random.Next(1, 12));                                     // any UTF-16 unit
            default:
                var builder = new StringBuilder();
                for (var i = random.Next(1, 6); i > 0; i--)
                {
                    builder.Append(Fragments[random.Next(Fragments.Length)]);
                }
                return builder.ToString();
        }
    }

    /// <summary>Uniformly random UTF-16 code units, which includes unpaired surrogates.</summary>
    private static string RandomChars(Random random, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = (char)random.Next(0, 0x10000);
        }
        return new string(chars);
    }

    private static Profile RandomProfile(Random random) => new()
    {
        Name = RandomName(random)!,
        ProfileId = Guid.NewGuid(),
        CreatedOn = new DateTime(
            random.NextInt64(DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks),
            random.Next(2) == 0 ? DateTimeKind.Unspecified : DateTimeKind.Utc),
        IsProfileActive = random.Next(2) == 0,
        Devices = [.. Enumerable.Range(0, random.Next(0, 4)).Select(_ => RandomDevice(random))],
    };

    private static ProfileDevice RandomDevice(Random random) => new()
    {
        DeviceName = RandomName(random)!,
        DevicePartName = RandomName(random)!,
        FriendlyName = random.Next(2) == 0 ? null : RandomName(random),
        MacAddress = RandomName(random)!,
        DeviceSerialNo = RandomName(random)!,
        SamplingFrequency = random.Next(4) == 0 ? random.Next(int.MinValue, int.MaxValue) : random.Next(1, 22001),
        Channels = [.. Enumerable.Range(0, random.Next(0, 9)).Select(i => new ProfileChannel
        {
            Name = RandomName(random)!,
            Type = random.Next(4) == 0 ? RandomName(random)! : (random.Next(2) == 0 ? "Analog" : "Digital"),
            IsChannelActive = random.Next(3) != 0,
            Index = random.Next(5) == 0 ? null : i,
            SerialNo = RandomName(random)!,
            Settings = random.Next(3) == 0
                ? null
                : new ChannelUserSettings("", RandomName(random), random.Next(2) == 0, random.Next(2) == 0 ? null : "#ff7b1fa2"),
        })],
    };

    #endregion

    #region The oracle

    /// <summary>
    /// What a value reads back as, written from the XML 1.0 rules rather than from the code under
    /// test: <c>Char ::= #x9 | #xA | #xD | [#x20-#xD7FF] | [#xE000-#xFFFD] | [#x10000-#x10FFFF]</c>.
    /// </summary>
    private static string ExpectedText(string? written)
    {
        if (written is null) return string.Empty;

        var text = ExpectedCharacters(written).Replace("\r\n", "\n").Replace('\r', '\n');
        return text.All(c => c is ' ' or '\t' or '\n') ? string.Empty : text;
    }

    /// <summary>
    /// The part of <see cref="ExpectedText"/> that also applies to an attribute. A scale expression is
    /// in one, where line breaks and a value of only spaces do not change.
    /// </summary>
    private static string ExpectedCharacters(string written)
    {
        var builder = new StringBuilder(written.Length);
        for (var i = 0; i < written.Length; i++)
        {
            var c = written[i];
            if (char.IsHighSurrogate(c) && i + 1 < written.Length && char.IsLowSurrogate(written[i + 1]))
            {
                builder.Append(c).Append(written[++i]);
            }
            else if (c is '\t' or '\n' or '\r' || (c >= ' ' && c <= '\uD7FF') || (c >= '\uE000' && c <= '\uFFFD'))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('\uFFFD');
            }
        }

        return builder.ToString();
    }

    private static Profile ExpectedAfterReload(Profile written) => new()
    {
        Name = ExpectedText(written.Name),
        ProfileId = written.ProfileId,
        CreatedOn = written.CreatedOn,
        Devices = [.. written.Devices.Select(d => new ProfileDevice
        {
            DeviceName = ExpectedText(d.DeviceName),
            DevicePartName = ExpectedText(d.DevicePartName),
            // A blank name is no name, and the file has no element for it (#1415).
            FriendlyName = string.IsNullOrWhiteSpace(d.FriendlyName) ? null : ExpectedText(d.FriendlyName),
            MacAddress = ExpectedText(d.MacAddress),
            DeviceSerialNo = ExpectedText(d.DeviceSerialNo),
            SamplingFrequency = d.SamplingFrequency,
            Channels = [.. d.Channels.Where(c => c.IsChannelActive).Select(c => new ProfileChannel
            {
                // A blank channel name reads as the hardware name when the input is known (#1297).
                Name = string.IsNullOrWhiteSpace(ExpectedText(c.Name)) && c.Index is { } input
                    ? $"{(ExpectedText(c.Type).TrimStart().StartsWith("Digital", StringComparison.Ordinal) ? "DIO" : "AI")}{input}"
                    : ExpectedText(c.Name),
                Type = ExpectedText(c.Type),
                IsChannelActive = true,
                Index = c.Index,
                SerialNo = ExpectedText(d.DeviceSerialNo),
                Settings = c.Settings is { ScaleExpression: { } expression } settings
                    ? settings with { ScaleExpression = ExpectedCharacters(expression) }
                    : c.Settings,
            })],
        })],
    };

    private static void AssertSame(Profile expected, Profile actual)
    {
        var where = $"profile {expected.ProfileId}";
        AssertText(expected.Name, actual.Name, $"{where} name");
        Assert.Equal(expected.CreatedOn, actual.CreatedOn);
        Assert.Equal(expected.CreatedOn.Kind, actual.CreatedOn.Kind);
        Assert.Equal(expected.Devices.Count, actual.Devices.Count);
        for (var d = 0; d < expected.Devices.Count; d++)
        {
            var (e, a) = (expected.Devices[d], actual.Devices[d]);
            AssertText(e.DeviceName, a.DeviceName, $"{where} device {d} name");
            AssertText(e.DevicePartName, a.DevicePartName, $"{where} device {d} part number");
            AssertText(e.FriendlyName, a.FriendlyName, $"{where} device {d} friendly name");
            AssertText(e.MacAddress, a.MacAddress, $"{where} device {d} MAC address");
            AssertText(e.DeviceSerialNo, a.DeviceSerialNo, $"{where} device {d} serial number");
            Assert.Equal(e.SamplingFrequency, a.SamplingFrequency);
            Assert.Equal(e.Channels.Count, a.Channels.Count);
            for (var c = 0; c < e.Channels.Count; c++)
            {
                var (ec, ac) = (e.Channels[c], a.Channels[c]);
                AssertText(ec.Name, ac.Name, $"{where} device {d} channel {c} name");
                AssertText(ec.Type, ac.Type, $"{where} device {d} channel {c} type");
                AssertText(ec.SerialNo, ac.SerialNo, $"{where} device {d} channel {c} serial number");
                Assert.Equal(ec.IsChannelActive, ac.IsChannelActive);
                Assert.Equal(ec.Index, ac.Index);
                // Its name is the name of the channel, which is compared above.
                Assert.Equal(ec.Settings, ac.Settings is null ? null : ac.Settings with { Name = ec.Settings?.Name ?? "" });
            }
        }
    }

    // Assert.Equal on strings would print the lone surrogates as '?', which hides the difference.
    private static void AssertText(string? expected, string? actual, string what) =>
        Assert.True(string.Equals(expected, actual, StringComparison.Ordinal),
            $"{what}: expected {Escape(expected)}, read back {Escape(actual)}");

    private static string Describe(Profile profile) =>
        $"name {Escape(profile.Name)}; devices: " + string.Join(" | ", profile.Devices.Select(d =>
            $"{Escape(d.DeviceName)} {Escape(d.DevicePartName)} {Escape(d.MacAddress)} {Escape(d.DeviceSerialNo)}; channels "
            + string.Join(", ", d.Channels.Where(c => c.IsChannelActive).Select(c => Escape(c.Name)))));

    private static string Escape(string? text)
    {
        if (text is null) return "null";
        var shown = text.Length > 40 ? text[..40] : text;
        var builder = new StringBuilder("\"");
        foreach (var c in shown)
        {
            builder.Append(c is >= ' ' and <= '~' ? c.ToString() : string.Create(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}"));
        }
        return builder.Append(text.Length > 40 ? $"\"…({text.Length} chars)" : "\"").ToString();
    }

    #endregion
}
