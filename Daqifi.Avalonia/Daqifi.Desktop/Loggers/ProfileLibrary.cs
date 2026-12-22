using System.Collections.ObjectModel;
using System.IO;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The saved profiles: the list on display and the file behind it.
/// </summary>
internal sealed class ProfileLibrary
{
    private readonly AppLogger AppLogger = AppLogger.Instance;

    /// <summary>
    /// The profiles file, behind one object that owns reading it, writing it and recovering a
    /// damaged one — see <see cref="ProfileXmlStore"/> for why (#184). Constructed with a path
    /// rather than reading the static one itself, which is what lets a test point it at a
    /// throwaway directory instead of the developer's real profiles.
    /// </summary>
    private readonly ProfileXmlStore _profileStore;

    internal ProfileLibrary(string filePath)
    {
        _profileStore = new ProfileXmlStore(filePath);
    }

    /// <summary>The profiles on display.</summary>
    public ObservableCollection<Profile> SubscribedProfiles { get; } = [];

    // @port: Daqifi.Desktop.Logger.LoggingManager.SubscribeProfile
    /// <summary>
    /// Saves a profile and adds it to <see cref="SubscribedProfiles"/>.
    /// </summary>
    /// <returns><c>true</c> when the profile was written to disk.</returns>
    /// <remarks>
    /// Diverges from upstream, which returns void and adds to the collection unconditionally. That
    /// is #184's silent data loss: <see cref="AddAndRemoveProfileXml"/> swallowed its own failure,
    /// so a profile that had never been persisted still appeared in the pane, looked saved, and
    /// was gone at the next launch.
    /// </remarks>
    public bool SubscribeProfile(Profile profile)
    {
        try
        {
            if (SubscribedProfiles.Contains(profile)) { return true; }

            if (!AddAndRemoveProfileXml(profile, true))
            {
                return false;
            }

            SubscribedProfiles.Add(profile);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Error Subscribe Profile");
            return false;
        }
    }

    /// <summary>
    /// The one-shot message telling the user that their profiles file was damaged and where it
    /// went, or <c>null</c> when there is nothing to report. Surfaced by the Profiles pane, which
    /// is where someone wondering what happened to their profiles is looking.
    /// </summary>
    public string? TakeProfileRecoveryNotice() => _profileStore.TakeQuarantineNotice();

    // @port: Daqifi.Desktop.Logger.LoggingManager.UpdateProfileInXml
    /// <summary>
    /// Writes an edited profile back to the file.
    /// </summary>
    /// <returns><c>true</c> when the edit reached disk.</returns>
    /// <remarks>
    /// Upstream edits the existing element field by field and gives up when the profile is not in
    /// the file. This replaces the element wholesale, and ADDS it when it is missing, for two
    /// reasons. Upstream's version silently dropped every device edit whenever the element had no
    /// <c>&lt;Devices&gt;</c> child, because <c>devicesElement?.RemoveAll()</c> and
    /// <c>devicesElement?.Add(...)</c> both no-op on a null. And once a damaged file has been
    /// quarantined the file is empty while the pane still holds the user's profiles, so "not in
    /// the file" is a state the app has to write its way out of rather than refuse for ever —
    /// which is the whole complaint in #184.
    /// </remarks>
    public bool UpdateProfileInXml(Profile profile)
    {
        try
        {
            // Under the writers' lock, so a save in another window is not lost (#512 review).
            _profileStore.Edit(doc =>
            {
                var updated = ProfileXmlStore.BuildProfileElement(profile);
                var existing = ProfileXmlStore.FindProfileElement(doc, profile.ProfileId);

                if (existing != null)
                {
                    existing.ReplaceWith(updated);
                }
                else
                {
                    AppLogger.Warning($"Profile with ID {profile.ProfileId} was not in the profiles file; writing it back.");
                    doc.Root?.Add(updated);
                }

                return true;
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Error updating profile in XML");
            return false;
        }
    }

    // @port: Daqifi.Desktop.Logger.LoggingManager.AddAndRemoveProfileXml
    /// <summary>
    /// Adds or removes a profile in the file. A null <paramref name="profile"/> only ensures the
    /// file exists — how startup creates it on a fresh install.
    /// </summary>
    /// <returns><c>true</c> when the file was written.</returns>
    /// <remarks>
    /// Diverges from upstream by reporting failure to the caller instead of swallowing it into a
    /// log line, and by no longer touching <see cref="SubscribedProfiles"/>: the removal used to
    /// happen here, BEFORE the save, so a failed write left the profile gone from the pane and
    /// still in the file, reappearing at the next launch (#184). The collection is the caller's
    /// business now, and it is updated only once the write has actually succeeded.
    /// </remarks>
    public bool AddAndRemoveProfileXml(Profile? profile, bool AddProfileFlag)
    {
        try
        {
            // Under the writers' lock, so a save in another window is not lost (#512 review).
            _profileStore.Edit(doc =>
            {
                if (profile != null)
                {
                    if (AddProfileFlag)
                    {
                        doc.Root?.Add(ProfileXmlStore.BuildProfileElement(profile));
                    }
                    else
                    {
                        ProfileXmlStore.FindProfileElement(doc, profile.ProfileId)?.Remove();
                    }
                }

                return true;
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Error Setting Selected profile");
            return false;
        }
    }

    // @port: Daqifi.Desktop.Logger.LoggingManager.LoadProfilesFromXml
    /// <summary>
    /// Replaces <see cref="SubscribedProfiles"/> with what the profiles file holds, and returns it.
    /// </summary>
    /// <remarks>
    /// The collection is NOT cleared up front. Upstream cleared it before attempting the load, so
    /// a file that failed to parse emptied the Profiles pane while the file on disk still held
    /// every profile — a load destroying state it never successfully replaced (#184). A failed
    /// load now leaves the pane exactly as it was, and the unreadable file has been moved aside so
    /// that saving works again.
    /// </remarks>
    public List<Profile> Load()
    {
        if (!_profileStore.TryLoad(out var loadedProfiles))
        {
            return SubscribedProfiles.ToList();
        }

        SubscribedProfiles.Clear();
        foreach (var profile in loadedProfiles)
        {
            SubscribedProfiles.Add(profile);
        }

        return loadedProfiles;
    }

    /// <summary>
    /// The startup read of the profiles file: creates it on a fresh install, moves a damaged one
    /// aside (the Profiles pane reports it once, see <see cref="TakeProfileRecoveryNotice"/>), and
    /// fills <see cref="SubscribedProfiles"/>.
    /// </summary>
    /// <remarks>
    /// Called by the app's instance as it is created, which is what makes it run once and on every
    /// head. Neither call throws — each reports a failure by its return value and its log line —
    /// so a bad file cannot fail the construction that every logging feature depends on.
    /// </remarks>
    internal void LoadSavedProfiles()
    {
        AddAndRemoveProfileXml(null, false);
        Load();
    }

    /// <summary>
    /// Saves each of <paramref name="candidates"/> whose ID is not in the profiles file and not on
    /// display, in one write, and then shows them. Used by the import from an earlier version
    /// (#512). A profile that is already here is never replaced, even when the two differ.
    /// </summary>
    /// <remarks>
    /// Both are checked. The file, because another copy of the app may have written to it since
    /// this one loaded it. The display, because after a damaged file was moved aside the pane can
    /// hold profiles that the new file does not have yet. The read, the check and the write are one
    /// step under the writers' lock (<see cref="ProfileXmlStore.Edit"/>), so a profile that another
    /// window saves meanwhile is kept. The same write records that the import ran
    /// (<see cref="ProfileXmlStore.ImportRecordAttribute"/>), so the record exists exactly when
    /// the work does. When the file already has the record, nothing is added and nothing is
    /// written: a profile missing then was deleted by the user (#512 review round 3).
    /// </remarks>
    /// <returns>The profiles added, in the order given.</returns>
    /// <exception cref="IOException">The profiles file could not be read or written. Nothing was added.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    internal List<Profile> AddProfilesNotYetSaved(IEnumerable<Profile> candidates)
    {
        var added = new List<Profile>();

        _profileStore.Edit(doc =>
        {
            // The import ran here before: a profile missing now was deleted by the user, so nothing
            // is added and nothing is written (#512 review round 3).
            if (ProfileXmlStore.HasImportRecord(doc))
            {
                return false;
            }

            foreach (var profile in candidates)
            {
                // The file check also catches the same ID twice in candidates: the first is in doc by now.
                if (ProfileXmlStore.FindProfileElement(doc, profile.ProfileId) is not null
                    || SubscribedProfiles.Any(p => p.ProfileId == profile.ProfileId))
                {
                    continue;
                }

                doc.Root?.Add(ProfileXmlStore.BuildProfileElement(profile));
                added.Add(profile);
            }

            // In the same write as the profiles, so a run cut off at any point leaves both or
            // neither (#512 review round 3). Written even when nothing was added: the import ran.
            ProfileXmlStore.SetImportRecord(doc);
            return true;
        });

        foreach (var profile in added)
        {
            SubscribedProfiles.Add(profile);
        }

        return added;
    }

    /// <summary>The profiles file this manager reads and writes.</summary>
    internal string ProfilesFilePath => _profileStore.FilePath;

    /// <summary>
    /// Whether this user's profiles file records that the import from an earlier version ran or
    /// was dismissed. The import asks this first, so a finished part ends before the old file is
    /// read (#512 review round 4). Read only; <c>false</c> when the file cannot be read, and the
    /// import then finds out under the writers' lock.
    /// </summary>
    internal bool HasEarlierVersionImportRecord()
    {
        try
        {
            ProfileXmlStore.ReadWithoutRepair(_profileStore.FilePath, out var recorded);
            return recorded;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Records in the profiles file that the import from an earlier version is finished with,
    /// without adding anything: what the user's Dismiss means. Best effort: logged, never thrown.
    /// </summary>
    /// <returns>Whether the file now has the record.</returns>
    internal bool RecordEarlierVersionImport()
    {
        try
        {
            _profileStore.Edit(doc =>
            {
                ProfileXmlStore.SetImportRecord(doc);
                return true;
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, "Could not record that the import of profiles from an earlier DAQiFi version is finished with");
            return false;
        }
    }
}
