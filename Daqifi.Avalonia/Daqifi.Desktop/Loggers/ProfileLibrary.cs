using System.Collections.ObjectModel;
using System.IO;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The saved profiles: the list the panes show and the file behind it (<see cref="ProfileXmlStore"/>).
/// </summary>
/// <remarks>
/// The list and the file must agree (#184). So a write comes first and the list changes only when
/// the write worked, and a read that failed leaves the list as it was. A failure is returned, not
/// thrown, except where a member says so. <see cref="LoggingManager"/> has the one instance that
/// the app uses. The file must be read once in a process, before the panes bind to the list: a later
/// read replaces each <see cref="Profile"/> under an open edit (#544).
/// </remarks>
/// <param name="filePath">The profiles file. A test gives a path of its own.</param>
internal sealed class ProfileLibrary(string filePath)
{
    /// <summary>The profiles file of this user, beside the database and the logs.</summary>
    internal static readonly string DefaultFilePath =
        Path.Combine(AppDataPaths.DataDirectory, "DAQifiProfilesConfiguration.xml");

    private readonly AppLogger _appLogger = AppLogger.Instance;
    private readonly ProfileXmlStore _store = new(filePath);

    /// <summary>The saved profiles, in the order of the file.</summary>
    public ObservableCollection<Profile> Profiles { get; } = [];

    /// <summary>The profiles file.</summary>
    public string FilePath => _store.FilePath;

    /// <summary>
    /// The message that the profiles file was damaged and where it went, once, or <c>null</c> when
    /// there is nothing to report. The Profiles pane shows it.
    /// </summary>
    public string? TakeRecoveryNotice() => _store.TakeQuarantineNotice();

    // @port: Daqifi.Desktop.Logger.LoggingManager.SubscribeProfile
    // @port: Daqifi.Desktop.Logger.LoggingManager.AddAndRemoveProfileXml (now Add, Remove and LoadAtStartup)
    /// <summary>Saves a profile and adds it to <see cref="Profiles"/>.</summary>
    /// <returns><c>true</c> when the profile is on disk.</returns>
    public bool Add(Profile profile)
    {
        try
        {
            if (Profiles.Contains(profile)) { return true; }

            _store.Edit(doc =>
            {
                doc.Root?.Add(ProfileXmlStore.BuildProfileElement(profile));
                return true;
            });
            Profiles.Add(profile);
            return true;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Could not save a new profile");
            return false;
        }
    }

    // @port: Daqifi.Desktop.Logger.LoggingManager.UpdateProfileInXml
    /// <summary>
    /// Writes an edited profile back to the file. A profile that is not in the file is added: after a
    /// damaged file was moved aside, the file is empty and the list still has the profiles.
    /// </summary>
    /// <returns><c>true</c> when the edit is on disk.</returns>
    public bool Update(Profile profile)
    {
        try
        {
            _store.Edit(doc =>
            {
                var updated = ProfileXmlStore.BuildProfileElement(profile);
                if (ProfileXmlStore.FindProfileElement(doc, profile.ProfileId) is { } existing)
                {
                    existing.ReplaceWith(updated);
                }
                else
                {
                    _appLogger.Warning($"Profile with ID {profile.ProfileId} was not in the profiles file; writing it back.");
                    doc.Root?.Add(updated);
                }

                return true;
            });
            return true;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Could not save an edited profile");
            return false;
        }
    }

    /// <summary>Deletes a profile from the file and from <see cref="Profiles"/>.</summary>
    /// <returns><c>true</c> when the profile was deleted; <c>false</c> when the write failed.</returns>
    public bool Remove(Profile profile)
    {
        try
        {
            _store.Edit(doc =>
            {
                ProfileXmlStore.FindProfileElement(doc, profile.ProfileId)?.Remove();
                return true;
            });
            Profiles.Remove(profile);
            return true;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Could not delete a profile");
            return false;
        }
    }

    // @port: Daqifi.Desktop.Logger.LoggingManager.LoadProfilesFromXml
    /// <summary>
    /// Replaces <see cref="Profiles"/> with the profiles in the file. When the file cannot be read,
    /// the list stays as it is.
    /// </summary>
    /// <returns>The profiles in the list after the load.</returns>
    public List<Profile> Load()
    {
        if (_store.TryLoad(out var loaded))
        {
            Profiles.Clear();
            foreach (var profile in loaded)
            {
                Profiles.Add(profile);
            }
        }

        return [.. Profiles];
    }

    /// <summary>
    /// The read at the start of the app. It makes the file on a new installation, and moves a damaged
    /// one aside (<see cref="TakeRecoveryNotice"/>). It never throws, because each logging feature
    /// needs the <see cref="LoggingManager"/> that calls it.
    /// </summary>
    public void LoadAtStartup()
    {
        try
        {
            _store.Edit(static _ => true);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Could not write the profiles file at the start of the app");
        }

        Load();
    }

    /// <summary>
    /// The import from an earlier version (#512): saves each candidate whose ID is not in the file and
    /// not in <see cref="Profiles"/>, in one write, and then shows them. A profile that is already
    /// here is never replaced.
    /// </summary>
    /// <remarks>
    /// The file is checked because another window can have written to it since this one read it. The
    /// list is checked because, after a damaged file was moved aside, it can hold profiles that the
    /// new file does not have. The same write records that the import ran, so a run that is cut off
    /// leaves both or neither. When the file has that record already, nothing is added or written: the
    /// user deleted a profile that is missing then.
    /// </remarks>
    /// <returns>The profiles added, in the order given.</returns>
    /// <exception cref="IOException">The file could not be read or written. Nothing was added.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    public List<Profile> AddNotYetSaved(IEnumerable<Profile> candidates)
    {
        var added = new List<Profile>();

        _store.Edit(doc =>
        {
            if (ProfileXmlStore.HasImportRecord(doc))
            {
                return false;
            }

            foreach (var profile in candidates)
            {
                // The file check also finds an ID that is twice in candidates: the first is in doc by now.
                if (ProfileXmlStore.FindProfileElement(doc, profile.ProfileId) is not null
                    || Profiles.Any(p => p.ProfileId == profile.ProfileId))
                {
                    continue;
                }

                doc.Root?.Add(ProfileXmlStore.BuildProfileElement(profile));
                added.Add(profile);
            }

            ProfileXmlStore.SetImportRecord(doc);
            return true;
        });

        foreach (var profile in added)
        {
            Profiles.Add(profile);
        }

        return added;
    }

    /// <summary>
    /// Whether the file records that the import from an earlier version ran or was dismissed. Read
    /// only. <c>false</c> when the file cannot be read: the import then finds out under the lock.
    /// </summary>
    public bool HasImportRecord()
    {
        try
        {
            ProfileXmlStore.ReadWithoutRepair(FilePath, out var recorded);
            return recorded;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Records in the file that the import from an earlier version is finished, and adds nothing: the
    /// user chose Dismiss.
    /// </summary>
    /// <returns>Whether the file now has the record.</returns>
    public bool RecordImport()
    {
        try
        {
            _store.Edit(doc =>
            {
                ProfileXmlStore.SetImportRecord(doc);
                return true;
            });
            return true;
        }
        catch (Exception ex)
        {
            _appLogger.Warning(ex, "Could not record that the import of profiles from an earlier DAQiFi version is finished with");
            return false;
        }
    }
}
