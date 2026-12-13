using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace MuMuClean
{
    static class LocalRecovery
    {
        internal static string Key(string value)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant().Substring(0, 20);
        }

        internal static string FileHash(string path)
        {
            using (var file = File.OpenRead(path))
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        internal static Dictionary<string, string> Read(string path)
        {
            var state = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
            if (state == null) throw new InvalidOperationException("恢复记录无法读取。");
            return state;
        }

        internal static void ClearReadOnly(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
            catch { }
        }

        internal static void SafeDelete(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return;
            ClearReadOnly(path);
            File.Delete(path);
        }

        internal static void Save(string path, Dictionary<string, string> state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".new";
            ClearReadOnly(temporary);
            byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(state));
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Replace(temporary, path, null);
            }
            else File.Move(temporary, path);
        }

        internal static bool ArchiveSubdirectories(string parentDirectory, string archivePath)
        {
            if (!Directory.Exists(parentDirectory)) return false;
            string[] dirs = Directory.GetDirectories(parentDirectory);
            if (dirs.Length == 0) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(archivePath));
            string temp = archivePath + ".tmp";
            if (File.Exists(temp)) File.Delete(temp);
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (string dir in dirs)
                {
                    string folderName = Path.GetFileName(dir);
                    foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        string rel = folderName + "/" + file.Substring(dir.Length).TrimStart('\\', '/').Replace('\\', '/');
                        zip.CreateEntryFromFile(file, rel, CompressionLevel.Fastest);
                    }
                }
            }
            if (File.Exists(archivePath)) File.Replace(temp, archivePath, null);
            else File.Move(temp, archivePath);
            return true;
        }

        internal static void RestoreSubdirectories(string parentDirectory, string archivePath)
        {
            if (!File.Exists(archivePath)) return;
            Directory.CreateDirectory(parentDirectory);
            string baseFull = Path.GetFullPath(parentDirectory).TrimEnd('\\') + "\\";
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (String.IsNullOrEmpty(entry.Name)) continue;
                    string target = Path.GetFullPath(Path.Combine(parentDirectory, entry.FullName.Replace('/', '\\')));
                    if (!target.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    ClearReadOnly(target);
                    entry.ExtractToFile(target, true);
                }
            }
        }
    }
}
