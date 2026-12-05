using System;
using System.IO;
using UnityEngine;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// Where the Editor finds the upload connection string (<c>https://mbu_...@host</c>). The upload
    /// key can replace the scene a project's recordings replay against, so it never goes under
    /// Assets/ and never into a build:
    ///
    /// 1. the <see cref="EnvironmentVariable"/> environment variable, if set (CI, shared machines);
    /// 2. otherwise <see cref="FilePath"/>, in the project's UserSettings folder, which Unity's
    ///    .gitignore excludes from version control.
    /// </summary>
    public static class MoodyBluesUploadKey
    {
        public const string EnvironmentVariable = "MOODYBLUES_UPLOAD_KEY";

        /// <summary>Relative to the project root.</summary>
        public const string FilePath = "UserSettings/MoodyBluesUploadKey.txt";

        public const string NotSetMessage =
            "No upload key is set, so scenes cannot be uploaded. Copy the upload connection string from your project's " +
            "page in the MoodyBlues dashboard into MoodyBlues > Settings (it is stored in " + FilePath + ", which stays out of " +
            "version control), or set the " + EnvironmentVariable + " environment variable.";

        /// <summary>True if the environment variable is set, and so overrides the file.</summary>
        public static bool IsFromEnvironment => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable));

        /// <summary>The raw upload connection string from the environment or the file, or an empty string.</summary>
        public static string Read()
        {
            string fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment.Trim();
            return ReadFile();
        }

        /// <summary>The raw string stored in the file, ignoring the environment variable.</summary>
        public static string ReadFile()
        {
            try
            {
                return File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : "";
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: could not read {FilePath} - {ex.Message}");
                return "";
            }
        }

        /// <summary>Stores the upload connection string in the file; an empty string deletes the file.</summary>
        public static void WriteFile(string connectionString)
        {
            try
            {
                string text = connectionString?.Trim() ?? "";
                if (text.Length == 0)
                {
                    if (File.Exists(FilePath)) File.Delete(FilePath);
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, text);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: could not write {FilePath} - {ex.Message}");
            }
        }

        /// <summary>The upload connection. False (with a message saying what to fix) if none is set or it does not parse.</summary>
        public static bool TryGetConnection(out MoodyBluesConnection connection, out string error)
        {
            string text = Read();
            if (string.IsNullOrWhiteSpace(text))
            {
                connection = default;
                error = NotSetMessage;
                return false;
            }
            return MoodyBluesConnection.TryParse(text, MoodyBluesConnection.UploadKeyPrefix, out connection, out error);
        }
    }
}
