using System;
using System.Collections.Generic;
using System.IO;
using System.IO.IsolatedStorage;
using System.Security.Cryptography;
using System.Text;

namespace Mindscape.Raygun4Net.Storage
{
  public class IsolatedRaygunOfflineStorage : IRaygunOfflineStorage
  {
    private string _folderNameHash = null;
    private bool _legacyCleanupAttempted = false;
    private const string RaygunBaseDirectory = "Raygun";
    private const string RaygunFileFormat = ".json";

    private int _currentFileCounter = 0;

    public bool Store(string message, string apiKey)
    {
      // Do not store invalid messages.
      if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(apiKey))
      {
        return false;
      }

      using (var storage = GetIsolatedStorageScope())
      {
        // Get the directory within isolated storage to hold our data.
        var localDirectory = GetLocalDirectory(apiKey);

        if (string.IsNullOrEmpty(localDirectory))
        {
          return false;
        }

        // Create the destination if it's not there.
        if (!EnsureDirectoryExists(storage, localDirectory))
        {
          return false;
        }

        var searchPattern = Path.Combine(localDirectory, $"*{RaygunFileFormat}");
        var maxReports = Math.Min(RaygunSettings.Settings.MaxCrashReportsStoredOffline, RaygunSettings.MaxCrashReportsStoredOfflineHardLimit);

        // We can only save the report if we have not reached the report count limit.
        if (storage.GetFileNames(searchPattern).Length >= maxReports)
        {
          return false;
        }

        // Build up our file information.
        var filename = GetUniqueAscendingJsonName();
        var localFilePath = Path.Combine(localDirectory, filename);

        // Write the contents to storage.
        using (var stream = new IsolatedStorageFileStream(localFilePath, FileMode.OpenOrCreate, FileAccess.Write, storage))
        {
          using (var writer = new StreamWriter(stream, Encoding.Unicode))
          {
            writer.Write(message);
            writer.Flush();
            writer.Close();
          }
        }
      }

      return true;
    }

    private bool EnsureDirectoryExists(IsolatedStorageFile storage, string localDirectory)
    {
      bool success = true;

      try
      {
        storage.CreateDirectory(localDirectory);
      }
      catch
      {
        success = false;
      }

      return success;
    }

    public IList<IRaygunFile> FetchAll(string apiKey)
    {
      var files = new List<IRaygunFile>();

      if (string.IsNullOrEmpty(apiKey))
      {
        return files;
      }

      using (var storage = GetIsolatedStorageScope())
      {
        // Get the directory within isolated storage to hold our data.
        var localDirectory = GetLocalDirectory(apiKey);

        if (string.IsNullOrEmpty(localDirectory))
        {
          return files;
        }

        // We must ensure the local directory exists before we look for files..
        if (!EnsureDirectoryExists(storage, localDirectory))
        {
          return files;
        }

        // Look for all the files within our working local directory.
        var fileNames = storage.GetFileNames(Path.Combine(localDirectory, $"*{RaygunFileFormat}"));

        // Take action on each file.
        foreach (var name in fileNames)
        {
          var stream = new IsolatedStorageFileStream(Path.Combine(localDirectory, name), FileMode.Open, storage);

          // Read the contents and put it into our own structure.
          using (var reader = new StreamReader(stream))
          {
            string contents = reader.ReadToEnd();

            files.Add(new RaygunFile()
            {
              Name = name,
              Contents = contents
            });
          }
        }
      }

      return files;
    }

    public bool Remove(string name, string apiKey)
    {
      // We cannot remove based on invalid params.
      if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(apiKey))
      {
        return false;
      }

      using (var storage = GetIsolatedStorageScope())
      {
        // Get a list of the current files in storage.
        var localDirectory = GetLocalDirectory(apiKey);

        if (string.IsNullOrEmpty(localDirectory))
        {
          return false;
        }

        var localFilePath = Path.Combine(localDirectory, name);

        // We must ensure the local file exists before delete it.
        if (storage.GetFileNames(localFilePath)?.Length == 0)
        {
          return false;
        }

        storage.DeleteFile(localFilePath);

        return true;
      }
    }

    private IsolatedStorageFile GetIsolatedStorageScope()
    {
      return AppDomain.CurrentDomain?.ActivationContext != null ?
        IsolatedStorageFile.GetUserStoreForApplication() :
        IsolatedStorageFile.GetUserStoreForAssembly();
    }

    private string GetLocalDirectory(string apiKey)
    {
      // Attempt to perform the hash operation once.
      if (string.IsNullOrEmpty(_folderNameHash))
      {
        _folderNameHash = PerformHash(apiKey);

        // The folder name format changed when the hash algorithm moved from
        // MD5 to SHA256, so tidy up any legacy folders once per instance.
        if (_folderNameHash != null && !_legacyCleanupAttempted)
        {
          _legacyCleanupAttempted = true;
          TryCleanupLegacyFolders();
        }
      }

      // If successful return the correct path.
      return (_folderNameHash == null) ? null : Path.Combine(RaygunBaseDirectory, _folderNameHash);
    }

    private void TryCleanupLegacyFolders()
    {
      // Best effort only: failing to remove legacy data must never prevent
      // the current folder from being used.
      try
      {
        using (var storage = GetIsolatedStorageScope())
        {
          // Legacy folders are identified by their name format alone: the old
          // MD5 hash produced 32 hexadecimal characters, while the current
          // SHA256 hash produces 64. The MD5 hash itself cannot be recomputed
          // here, as MD5 is exactly what FIPS compliance mode disallows.
          foreach (var directoryName in storage.GetDirectoryNames(Path.Combine(RaygunBaseDirectory, "*")))
          {
            if (!IsLegacyFolderName(directoryName))
            {
              continue;
            }

            try
            {
              var legacyDirectory = Path.Combine(RaygunBaseDirectory, directoryName);

              foreach (var fileName in storage.GetFileNames(Path.Combine(legacyDirectory, "*")))
              {
                storage.DeleteFile(Path.Combine(legacyDirectory, fileName));
              }

              storage.DeleteDirectory(legacyDirectory);
            }
            catch
            {
              // Continue on to the next legacy folder.
            }
          }
        }
      }
      catch
      {
        // Legacy cleanup is optional housekeeping.
      }
    }

    private bool IsLegacyFolderName(string directoryName)
    {
      if (string.IsNullOrEmpty(directoryName) || directoryName.Length != 32)
      {
        return false;
      }

      foreach (var c in directoryName)
      {
        bool isHexDigit = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');

        if (!isHexDigit)
        {
          return false;
        }
      }

      return true;
    }

    private string PerformHash(string input)
    {
      // Use input string to calculate SHA256 hash. SHA256 is FIPS compliant,
      // unlike the MD5 hash used previously, which throws on machines with
      // FIPS compliance mode enabled.
      using (var hasher = SHA256.Create())
      {
        var inputBytes = Encoding.ASCII.GetBytes(input);
        var hashBytes = hasher.ComputeHash(inputBytes);

        // Convert the byte array to hexadecimal string
        var builder = new StringBuilder();

        foreach (var hashByte in hashBytes)
        {
          builder.Append(hashByte.ToString("X2"));
        }

        return builder.ToString();
      }
    }

    private string GetUniqueAscendingJsonName()
    {
      return $"{DateTime.UtcNow.Ticks}-{_currentFileCounter++}-{Guid.NewGuid().ToString()}{RaygunFileFormat}";
    }
  }
}