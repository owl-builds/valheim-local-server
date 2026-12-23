using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Автоматическое обнаружение профилей Valheim в Gale Mod Manager (через winsqlite3.dll и фолбэк по папкам).
    /// </summary>
    public static class GaleProfileService
    {
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_DONE = 101;
        private const int SQLITE_OPEN_READONLY = 1;
        private const int SQLITE_OPEN_READWRITE = 2;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr pStmt, int iCol);

        public static string GaleAppDataRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "com.kesomannen.gale");

        public static string? FindGaleDatabasePath(string? profileDir = null)
        {
            if (!string.IsNullOrWhiteSpace(profileDir))
            {
                string? curr = profileDir;
                for (int i = 0; i < 7 && !string.IsNullOrEmpty(curr); i++)
                {
                    string cand = Path.Combine(curr, "data.sqlite3");
                    if (File.Exists(cand)) return cand;
                    curr = Path.GetDirectoryName(curr);
                }
            }

            string defaultDb = Path.Combine(GaleAppDataRoot, "data.sqlite3");
            return File.Exists(defaultDb) ? defaultDb : null;
        }

        public static List<GaleProfileInfo> DiscoverProfiles(string? hintProfileDir = null)
        {
            var result = new List<GaleProfileInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string? dbPath = FindGaleDatabasePath(hintProfileDir);
            if (!string.IsNullOrEmpty(dbPath))
            {
                try
                {
                    var rows = QueryProfilesFromDb(dbPath);
                    foreach (var (name, path) in rows)
                    {
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        if (!Directory.Exists(path)) continue;
                        string norm = Path.GetFullPath(path).TrimEnd('\\', '/');
                        if (!seen.Add(norm)) continue;

                        result.Add(new GaleProfileInfo
                        {
                            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(norm) : name,
                            Path = norm,
                            HasBepInEx = File.Exists(Path.Combine(norm, @"BepInEx\core\BepInEx.Preloader.dll"))
                        });
                    }
                }
                catch { }
            }

            // Фолбэк: сканирование типового дерева профилей Gale
            foreach (string rel in new[] { @"valheim\profiles\valheim\profiles", @"valheim\profiles" })
            {
                string root = Path.Combine(GaleAppDataRoot, rel);
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        string norm = Path.GetFullPath(dir).TrimEnd('\\', '/');
                        if (!seen.Add(norm)) continue;
                        bool hasBep = File.Exists(Path.Combine(norm, @"BepInEx\core\BepInEx.Preloader.dll"));
                        if (!hasBep && result.Count > 0) continue;

                        result.Add(new GaleProfileInfo
                        {
                            Name = Path.GetFileName(norm),
                            Path = norm,
                            HasBepInEx = hasBep
                        });
                    }
                }
                catch { }
            }

            // Добавляем hint-папку, если пользователь выбрал нестандартное расположение
            if (!string.IsNullOrWhiteSpace(hintProfileDir) && Directory.Exists(hintProfileDir))
            {
                string norm = Path.GetFullPath(hintProfileDir).TrimEnd('\\', '/');
                if (seen.Add(norm))
                {
                    result.Add(new GaleProfileInfo
                    {
                        Name = Path.GetFileName(norm),
                        Path = norm,
                        HasBepInEx = File.Exists(Path.Combine(norm, @"BepInEx\core\BepInEx.Preloader.dll"))
                    });
                }
            }

            return result;
        }

        public static string? DetectDefaultGaleProfileDir()
        {
            var profiles = DiscoverProfiles();
            if (profiles.Count == 0) return null;

            // Приоритет: профиль с "Server" в имени и установленным BepInEx
            var best = profiles.Find(p => p.HasBepInEx && p.Name.Contains("Server", StringComparison.OrdinalIgnoreCase))
                ?? profiles.Find(p => p.HasBepInEx)
                ?? profiles[0];
            return best.Path;
        }

        private static List<(string Name, string Path)> QueryProfilesFromDb(string dbPath)
        {
            try
            {
                return QueryInternal(dbPath, SQLITE_OPEN_READONLY);
            }
            catch
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "valheim_panel_gale_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    string tempDb = Path.Combine(tempDir, "data.sqlite3");
                    CopyShared(dbPath, tempDb);
                    foreach (string suf in new[] { "-wal", "-shm" })
                    {
                        string sc = dbPath + suf;
                        if (File.Exists(sc))
                        {
                            try { CopyShared(sc, tempDb + suf); } catch { }
                        }
                    }
                    return QueryInternal(tempDb, SQLITE_OPEN_READWRITE);
                }
                finally
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        private static List<(string Name, string Path)> QueryInternal(string dbPath, int flags)
        {
            var list = new List<(string, string)>();
            byte[] pathBytes = Encoding.UTF8.GetBytes(dbPath + "\0");
            int rc = sqlite3_open_v2(pathBytes, out IntPtr db, flags, IntPtr.Zero);
            if (rc != SQLITE_OK)
            {
                if (db != IntPtr.Zero) sqlite3_close(db);
                throw new IOException("sqlite3_open_v2 error " + rc);
            }

            try
            {
                sqlite3_busy_timeout(db, 3000);
                byte[] sql = Encoding.UTF8.GetBytes("SELECT name, path FROM profiles WHERE lower(game_slug) = 'valheim' ORDER BY name\0");
                rc = sqlite3_prepare_v2(db, sql, -1, out IntPtr stmt, IntPtr.Zero);
                if (rc != SQLITE_OK) throw new IOException("sqlite3_prepare_v2 error " + rc);
                try
                {
                    while ((rc = sqlite3_step(stmt)) == SQLITE_ROW)
                    {
                        string name = ReadCol(stmt, 0);
                        string path = ReadCol(stmt, 1);
                        list.Add((name, path));
                    }
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
            finally
            {
                sqlite3_close(db);
            }
            return list;
        }

        private static string ReadCol(IntPtr stmt, int idx)
        {
            if (sqlite3_column_type(stmt, idx) == 5) return "";
            IntPtr ptr = sqlite3_column_text(stmt, idx);
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private static void CopyShared(string src, string dst)
        {
            using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
            inFs.CopyTo(outFs, 65536);
        }
    }
}
