// Downstream addition — no upstream counterpart, so no `// @port:` markers here.
// Upstream's LoggingManager does its own File.Exists/XDocument.Load/doc.Save inline in each of
// the four profile methods; this type exists to hold that file handling in ONE place where it
// can be made recoverable and tested against a throwaway path.

using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using System.Collections.ObjectModel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The profiles file (<c>DAQifiProfilesConfiguration.xml</c>) — reading it, writing it, and
/// recovering from a damaged one.
/// </summary>
/// <remarks>
/// <para>
/// This exists because of #184. Every recovery path in the old code was keyed on the file being
/// <b>absent</b>, so a file that was present but unparseable was never repaired: the load threw,
/// the pane went empty, and every subsequent save threw on the same
/// <see cref="XDocument.Load(string)"/> — for the life of that file, with nothing shown to the
/// user at any point. A power cut during <c>doc.Save</c> (a plain in-place overwrite) was enough
/// to produce it.
/// </para>
/// <para>
/// Three rules follow from that, and they are the whole point of this type:
/// </para>
/// <list type="number">
/// <item><description>
/// A file that cannot be read is <b>quarantined</b> — renamed aside, never deleted — so the next
/// write starts from a good document instead of failing for ever.
/// </description></item>
/// <item><description>
/// A write goes to a temporary file and is renamed over the real one, so an interrupted write
/// cannot leave the truncated file that starts this story.
/// </description></item>
/// <item><description>
/// A failure is <b>returned</b>, never swallowed into a log line the user never sees.
/// <see cref="TryLoad"/> says so with <c>false</c>; <see cref="Open"/> and <see cref="Save"/>
/// throw, and their callers in <see cref="ProfileLibrary"/> turn that into a <c>false</c> the
/// Profiles pane shows.
/// </description></item>
/// </list>
/// <para>
/// Not a singleton and not static: it takes its path, which is what lets the tests point it at a
/// temp directory instead of the developer's real
/// <c>~/Library/Application Support/DAQiFi</c>.
/// </para>
/// </remarks>
internal sealed class ProfileXmlStore
{
    private const string RootElementName = "Profiles";
    private const string ProfileElementName = "Profile";

    private readonly AppLogger _appLogger = AppLogger.Instance;

    /// <summary>
    /// Set when a damaged file has been moved aside and not yet reported to anyone. Read once,
    /// by <see cref="TakeQuarantineNotice"/> — see that method for why it is one-shot.
    /// </summary>
    private string? _pendingQuarantineNotice;

    internal ProfileXmlStore(string filePath)
    {
        FilePath = filePath;
    }

    /// <summary>Full path of the profiles XML file this store reads and writes.</summary>
    internal string FilePath { get; }

    /// <summary>
    /// Reads every profile in the file.
    /// </summary>
    /// <param name="profiles">
    /// The profiles read, or an empty list when there were none or the read failed. Never null.
    /// </param>
    /// <returns>
    /// <c>true</c> when the file was read (including the fresh-install case where there is no file
    /// yet); <c>false</c> when it could not be, in which case the caller <b>must keep whatever it
    /// already had</b> rather than replacing it with the empty list. That is the #184 regression:
    /// the old code cleared its collection before attempting the load, so one unparseable file
    /// emptied the Profiles pane while the file on disk still held every profile.
    /// </returns>
    internal bool TryLoad(out List<Profile> profiles)
    {
        profiles = [];

        try
        {
            // No file at all is the ordinary fresh-install case, not a fault: no profiles, nothing
            // to recover, and nothing to quarantine (a new install must not be littered with
            // .corrupt- files).
            if (!File.Exists(FilePath))
            {
                return true;
            }

            profiles = ReadProfiles(XDocument.Load(FilePath));
            return true;
        }
        catch (Exception ex) when (IsUnreadableContent(ex))
        {
            _appLogger.Error(ex, $"The profiles file could not be read and is being moved aside: {FilePath}");
            Quarantine();
            profiles = [];
            return false;
        }
        catch (Exception ex)
        {
            // Reached the file but could not read it — locked by another process, a permission
            // problem, an unmounted volume. The CONTENT is not implicated, so it is emphatically
            // not quarantined; the caller keeps what it has and the next attempt may well work.
            _appLogger.Error(ex, $"Reading the profiles file failed: {FilePath}");
            profiles = [];
            return false;
        }
    }

    /// <summary>
    /// Reads the profiles in a file that this app does not own: the one an earlier DAQiFi version
    /// left in <c>%ProgramData%\DAQiFi</c>, which the release WPF app still uses (#512).
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="TryLoad"/>, this never moves, repairs or creates the file. A damaged file
    /// stays where it is, because it is not this app's to move. The file is opened for reading only
    /// and shared for writing and deletion, so that the other app can still save it during the read.
    /// </remarks>
    /// <returns>The profiles in the file. An empty list when there is no file.</returns>
    /// <exception cref="Exception">
    /// The file could not be read. <see cref="IsUnreadableContent"/> tells whether its content is
    /// the cause (a damaged file) or the file could not be reached (locked, no access).
    /// </exception>
    internal static List<Profile> ReadWithoutRepair(string filePath) => ReadWithoutRepair(filePath, out _);

    /// <inheritdoc cref="ReadWithoutRepair(string)"/>
    /// <param name="filePath">The profiles file.</param>
    /// <param name="hasImportRecord">Whether the file says the import from an earlier version ran (<see cref="HasImportRecord"/>).</param>
    internal static List<Profile> ReadWithoutRepair(string filePath, out bool hasImportRecord)
    {
        hasImportRecord = false;
        XDocument document;
        try
        {
            // Opened, not tested with File.Exists first: File.Exists is also false for a file the
            // process may not look at, and "cannot read" must not pass for "nothing there" (#512
            // review round 3). Only a file or folder that is really not there counts as absent.
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            document = XDocument.Load(stream);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        hasImportRecord = HasImportRecord(document);
        return ReadProfiles(document);
    }

    /// <summary>
    /// The attribute on <c>&lt;Profiles&gt;</c> that records that the import from an earlier
    /// version ran (#512 review round 3).
    /// </summary>
    /// <remarks>
    /// It is written in the same atomic write as the profiles that the import adds, under the
    /// writers' lock, so the record and the work can only exist together: a run cut off at any
    /// point leaves both or neither. A separate marker file could not do that. Written after the
    /// work it could be lost, so a later run brought back a profile the user had deleted; written
    /// first it could stand without the work. Older builds ignore the attribute when they read the
    /// file and keep it when they write it.
    /// </remarks>
    internal const string ImportRecordAttribute = "importedFromEarlierVersion";

    /// <summary>Whether the document records that the import from an earlier version ran.</summary>
    internal static bool HasImportRecord(XDocument document) =>
        (string?)document.Root?.Attribute(ImportRecordAttribute) == "true";

    /// <summary>Records in the document that the import from an earlier version ran.</summary>
    internal static void SetImportRecord(XDocument document) =>
        document.Root?.SetAttributeValue(ImportRecordAttribute, "true");

    /// <summary>
    /// Reads the document, lets <paramref name="change"/> change it, and writes it back, while it
    /// holds the writers' lock (<see cref="AppDataFile.HoldWriteLock"/>) that every writer of this
    /// file takes, in this copy of the app or another.
    /// </summary>
    /// <remarks>
    /// <see cref="Save"/> replaces the file atomically, which keeps the XML whole, but it cannot
    /// keep a second writer's change: two windows that each read the file and then write it back
    /// lose the save of the one that wrote first (#512 review). With the lock, the second writer
    /// reads only after the first has written. The wait for the lock is short and bounded, because
    /// the Profiles pane saves on the UI thread (#512 review round 2).
    /// </remarks>
    /// <param name="change">Changes the document; returns whether there is anything to write.</param>
    /// <exception cref="IOException">
    /// Another writer held the lock for longer than <see cref="AppDataFile.WriteLockWait"/>, or the
    /// file could not be read or written. Nothing was written, and the caller can try again.
    /// </exception>
    internal void Edit(Func<XDocument, bool> change)
    {
        EnsureDirectory();
        using var held = AppDataFile.HoldWriteLock(FilePath);
        var document = Open();
        if (change(document))
        {
            Save(document);
        }
    }

    /// <summary>
    /// Opens the document for a write, creating an empty one when the file is absent and
    /// quarantining it when it is not well-formed XML.
    /// </summary>
    /// <remarks>
    /// Deliberately a narrower recovery than <see cref="TryLoad"/>'s: this quarantines only on
    /// XML that does not parse, not on content a reader would reject. A writer needs a document
    /// to append to and nothing more — it never has to interpret the profiles already in the
    /// file, so it is not in a position to declare them unreadable, and destroying them on its
    /// judgement would be a worse bug than the one being fixed.
    /// </remarks>
    /// <exception cref="IOException">The directory or file could not be accessed.</exception>
    internal XDocument Open()
    {
        EnsureDirectory();

        if (!File.Exists(FilePath))
        {
            return NewDocument();
        }

        try
        {
            return XDocument.Load(FilePath);
        }
        catch (XmlException ex)
        {
            _appLogger.Error(ex, $"The profiles file is not well-formed XML and is being moved aside: {FilePath}");

            if (!Quarantine())
            {
                // The damaged file is still sitting at FilePath. Handing back an empty document
                // would let the caller's Save rename straight over it and destroy the only copy of
                // the user's profiles — the one thing this type promises never to do. Fail the
                // write instead: the pane reports it, and the file survives to be recovered by
                // hand or by a later attempt.
                throw new IOException(
                    $"The profiles file at {FilePath} could not be read and could not be moved " +
                    "aside, so it has been left untouched.", ex);
            }

            return NewDocument();
        }
    }

    /// <summary>
    /// Writes the document over the profiles file, atomically.
    /// </summary>
    /// <remarks>
    /// Via a temporary file and a rename, because <see cref="XDocument.Save(string)"/> truncates
    /// the real file first: a power cut, a full disk or a crash part-way through that write is
    /// exactly how the half-written, unparseable file in #184 comes about.
    /// <see cref="AppDataFile.WriteAtomically"/> holds that rule for every file the app owns, and
    /// the reasons behind the temporary name.
    /// </remarks>
    /// <exception cref="IOException">The file could not be written.</exception>
    internal void Save(XDocument document)
    {
        EnsureDirectory();
        AppDataFile.WriteAtomically(FilePath, document.Save);
    }

    /// <summary>
    /// The message to show the user once, the first time they look at their profiles after a
    /// damaged file was moved aside; <c>null</c> when there is nothing to report.
    /// </summary>
    /// <remarks>
    /// One-shot — reading it clears it. The user needs to be told once why the pane they are
    /// looking at is empty and where their old file went; repeating it on every drawer open would
    /// be noise they cannot dismiss.
    /// </remarks>
    internal string? TakeQuarantineNotice() => Interlocked.Exchange(ref _pendingQuarantineNotice, null);

    /// <summary>
    /// Projects a profiles document into the model. Throws on content it cannot interpret, which
    /// is what <see cref="TryLoad"/> treats as a damaged file.
    /// </summary>
    private static List<Profile> ReadProfiles(XDocument document) =>
        document.Descendants(ProfileElementName).Select(p => new Profile
        {
            Name = (string)p.Element("Name"),
            ProfileId = (Guid)p.Element("ProfileID"),
            CreatedOn = (DateTime)p.Element("CreatedOn"),
            // <Devices> is defaulted the same way <Channels> is below, and for the same reason: a
            // container the writer may legitimately have left out is not a damaged file, and
            // passing the resulting null to ObservableCollection would throw and quarantine every
            // other profile in an otherwise readable file. A profile missing <ProfileID> or
            // <CreatedOn> still fails the read — those are not optional, and a profile without an
            // id can never be edited or deleted again.
            Devices = new ObservableCollection<ProfileDevice>(p.Element("Devices")?.Elements("Device").Select(d => new ProfileDevice
            {
                DeviceName = (string)d.Element("DeviceName"),
                DevicePartName = (string)d.Element("DevicePartNumber"),
                // Absent in files saved before #1415 and for a board with no name. An older version
                // ignores the element.
                FriendlyName = (string?)d.Element("FriendlyName"),
                MacAddress = (string)d.Element("MACAddress"),
                DeviceSerialNo = ReadDeviceSerial(d),
                InvalidSerialHex = ReadInvalidSerialHex(d),
                SamplingFrequency = (int)d.Element("SamplingFrequency"),
                // Files written before #184 omitted <Channels> entirely when a device had no
                // active channels (the two writers disagreed about it; they are now one). Default
                // to an empty list so those files still load and downstream code can call
                // .Where/.Select without a null check.
                Channels = d.Element("Channels")?.Elements("Channel").Select(c => new ProfileChannel
                {
                    Name = ReadChannelName(c),
                    Type = (string)c.Element("Type"),
                    IsChannelActive = (bool)c.Element("IsActive"),
                    // Absent in files saved before PR #678's review; activation then matches by name.
                    Index = (int?)c.Element("Index"),
                    // Absent in files saved before #999; activation then changes no setting. An
                    // older version ignores the element.
                    Settings = c.Element(ChannelSettingsElement) is { } settings
                        ? ChannelUserSettings.FromXml(ReadChannelName(c), settings)
                        : null,
                    SerialNo = ReadDeviceSerial(d)
                }).ToList() ?? []
            }).ToList() ?? [])
        }).ToList();

    /// <summary>
    /// The name of a profile channel. Earlier versions saved an empty name for a channel whose name
    /// the user cleared. It reads as the hardware name, for example AI0, when the file has the input
    /// number (#1297).
    /// </summary>
    private static string ReadChannelName(XElement channel)
    {
        var name = (string?)channel.Element("Name");
        if (!string.IsNullOrWhiteSpace(name) || (int?)channel.Element("Index") is not { } index)
        {
            return name ?? string.Empty;
        }

        var isDigital = ((string?)channel.Element("Type"))?.TrimStart().StartsWith("Digital", StringComparison.Ordinal) == true;
        return $"{(isDigital ? "DIO" : "AI")}{index}";
    }

    /// <summary>
    /// The element that holds the scaling and the colour of a profile channel (issue #999). Its name
    /// is in <c>&lt;Name&gt;</c>, where each version of the app reads it.
    /// </summary>
    private const string ChannelSettingsElement = "Settings";

    /// <summary>
    /// The element that holds a profile device's serial in the hex form the app shows (issue #553).
    /// </summary>
    internal const string DeviceSerialHexElement = "DeviceSerialHex";

    /// <summary>
    /// The stored decimal serial of a profile device: the value of
    /// <c>&lt;DeviceSerialHex&gt;</c> read as hex when it holds one, else the text of
    /// <c>&lt;DeviceSerialNo&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The app shows a serial only in the hex form, so a serial that a person copies off the screen
    /// into this file is hex. Its text alone does not always tell: <c>0000000000000400</c> is board
    /// <c>1024</c> in hex and board <c>400</c> in decimal. So the element gives the format. The
    /// writer puts the same serial in both elements. <c>&lt;DeviceSerialHex&gt;</c> is read as hex
    /// only and <c>&lt;DeviceSerialNo&gt;</c> as decimal only, so the copied text selects its own
    /// board (issue #553).
    /// </para>
    /// <para>
    /// When the two elements do not agree, <c>&lt;DeviceSerialHex&gt;</c> wins: the screen shows
    /// no decimal serial to copy, so a hand edit is the hex one. A file from before #553 has no
    /// <c>&lt;DeviceSerialHex&gt;</c> and reads as before. A blank or damaged
    /// <c>&lt;DeviceSerialHex&gt;</c> is ignored here, and a blank one is the same as none. A
    /// damaged one is not a damaged file: <see cref="ReadInvalidSerialHex"/> keeps its text, and
    /// activation refuses that profile with the reason. An older version of the app ignores the
    /// element.
    /// </para>
    /// </remarks>
    private static string? ReadDeviceSerial(XElement device) =>
        Daqifi.Core.Device.DeviceIdentity.TryParseSerialHex((string?)device.Element(DeviceSerialHexElement), out var fromHex)
            ? fromHex
            : (string?)device.Element("DeviceSerialNo");

    /// <summary>
    /// The text of a <c>&lt;DeviceSerialHex&gt;</c> that is not blank and is not a hex serial, or
    /// <see langword="null"/> (<see cref="ProfileDevice.InvalidSerialHex"/>, issue #553 review).
    /// </summary>
    private static string? ReadInvalidSerialHex(XElement device) =>
        (string?)device.Element(DeviceSerialHexElement) is { } text
        && !string.IsNullOrWhiteSpace(text)
        && !Daqifi.Core.Device.DeviceIdentity.TryParseSerialHex(text, out _)
            ? text
            : null;

    /// <summary>
    /// Builds the <c>&lt;Profile&gt;</c> element written to the file, for a new and for an edited
    /// profile. Each text value goes through <see cref="XmlText"/>: one character that XML cannot
    /// hold makes the save of the whole file throw.
    /// </summary>
    internal static XElement BuildProfileElement(Profile profile) =>
        new(ProfileElementName,
            new XElement("Name", XmlText(profile.Name)),
            new XElement("ProfileID", profile.ProfileId),
            new XElement("CreatedOn", profile.CreatedOn),
            new XElement("Devices",
                from device in profile.Devices
                select new XElement("Device",
                    new XElement("DeviceName", XmlText(device.DeviceName)),
                    new XElement("DevicePartNumber", XmlText(device.DevicePartName)),
                    string.IsNullOrWhiteSpace(device.FriendlyName)
                        ? null
                        : new XElement("FriendlyName", XmlText(device.FriendlyName)),
                    new XElement("MACAddress", XmlText(device.MacAddress)),
                    new XElement("DeviceSerialNo", XmlText(device.DeviceSerialNo)),
                    // The serial as the app shows it, for a person who edits the file (#553). Left
                    // out when the stored serial is not a decimal number, so it never names a
                    // different board. A hand edit the reader could not read is written back as
                    // it is, so a save does not turn it into the board of the decimal serial.
                    (device.InvalidSerialHex ?? Daqifi.Core.Device.DeviceIdentity.FormatSerialHex(device.DeviceSerialNo)) is { } hex
                        ? new XElement(DeviceSerialHexElement, XmlText(hex))
                        : null,
                    new XElement("Channels",
                        from channel in device.Channels
                        where channel.IsChannelActive
                        select new XElement("Channel",
                            new XElement("Name", XmlText(channel.Name)),
                            new XElement("Type", XmlText(channel.Type)),
                            new XElement("IsActive", channel.IsChannelActive),
                            // Left out when unknown, so a file stays in the shape older readers know.
                            channel.Index is int index ? new XElement("Index", index) : null,
                            channel.Settings is { } settings
                                ? new XElement(ChannelSettingsElement,
                                    (settings with {
                                        ScaleExpression = XmlText(settings.ScaleExpression),
                                        ScaledUnit = XmlText(settings.ScaledUnit),
                                    }).ToXmlAttributes())
                                : null
                        )
                    ),
                    new XElement("SamplingFrequency", device.SamplingFrequency)
                )
            )
        );

    /// <summary>
    /// <paramref name="text"/> with each character that XML 1.0 cannot hold replaced by U+FFFD,
    /// the Unicode replacement character.
    /// </summary>
    /// <remarks>
    /// <c>XDocument.Save</c> throws <see cref="ArgumentException"/> for a control character such as
    /// U+0007, for a lone surrogate such as U+D800 and for U+FFFE and U+FFFF. A channel name can hold
    /// one, because the NAME box takes anything the user pastes, and so can the device fields, which
    /// come from the board. Replaced, not dropped: the user sees where the character was, and two
    /// names that differ only there stay different. The new name reads back and saves unchanged. A
    /// valid surrogate pair, such as an emoji, is kept.
    /// </remarks>
    private static string? XmlText(string? text)
    {
        if (text is null || text.All(XmlConvert.IsXmlChar))
        {
            return text;
        }

        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i + 1 < chars.Length && XmlConvert.IsXmlSurrogatePair(chars[i + 1], chars[i]))
            {
                i++;
            }
            else if (!XmlConvert.IsXmlChar(chars[i]))
            {
                chars[i] = '\uFFFD';
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// Finds a profile element by id, tolerating entries with no <c>&lt;ProfileID&gt;</c> at all —
    /// a cast to <c>Guid</c> throws on those, which would take out the whole operation over one
    /// damaged entry.
    /// </summary>
    internal static XElement? FindProfileElement(XDocument document, Guid profileId) =>
        document.Descendants(ProfileElementName)
            .FirstOrDefault(p => (Guid?)p.Element("ProfileID") == profileId);

    /// <summary>
    /// Whether an exception means the file's CONTENT is unusable — as opposed to the file being
    /// momentarily out of reach, which must never cost the user their profiles.
    /// </summary>
    /// <remarks>
    /// The list is explicit rather than a catch-all on purpose, because getting it wrong destroys
    /// data in one direction and leaves the permanent failure of #184 in place in the other:
    /// <list type="bullet">
    /// <item><description><see cref="XmlException"/> — not well-formed.</description></item>
    /// <item><description>
    /// <see cref="ArgumentNullException"/> — an <c>XElement</c> conversion on a missing element;
    /// <see cref="FormatException"/>, <see cref="OverflowException"/>,
    /// <see cref="InvalidCastException"/> — well-formed XML whose values are not the Guid,
    /// DateTime, int or bool the reader casts them to.
    /// </description></item>
    /// </list>
    /// <see cref="IOException"/> and <see cref="UnauthorizedAccessException"/> are deliberately
    /// absent: a locked or unreadable file is a working file the process cannot see right now.
    /// </remarks>
    internal static bool IsUnreadableContent(Exception exception) =>
        exception is XmlException
            or FormatException
            or ArgumentNullException
            or OverflowException
            or InvalidCastException;

    /// <summary>
    /// Moves the damaged file aside so the next write starts from a good document.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the damaged file is safely out of the way. <c>false</c> means it is still
    /// sitting at <see cref="FilePath"/>, which callers that are about to write MUST treat as a
    /// refusal — see <see cref="Open"/>.
    /// </returns>
    /// <remarks>
    /// RENAMED, never deleted. It is the user's profiles: an unparseable file is very often still
    /// readable by hand (one bad character in an otherwise intact list), and a truncated one still
    /// holds most of what it held. The timestamp gives repeated recoveries different names;
    /// <see cref="AppDataFile.MoveAside"/> is what makes that a guarantee rather than a hope.
    /// </remarks>
    private bool Quarantine()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        if (AppDataFile.MoveAside(FilePath, $"{FilePath}.corrupt-{stamp}") is not { } quarantinePath)
        {
            return false;
        }

        _appLogger.Warning($"The damaged profiles file was moved to {quarantinePath}; profiles will save normally from now on.");
        _pendingQuarantineNotice =
            $"Your saved profiles could not be read, so the damaged file was moved to {quarantinePath}. " +
            "Profiles you create from now on will save normally.";
        return true;
    }

    private static XDocument NewDocument() => new(new XElement(RootElementName));

    // Path.GetDirectoryName returns null for a root path and empty for a bare filename; neither
    // is a directory anything needs created, and Directory.CreateDirectory("") throws.
    private void EnsureDirectory()
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
