using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Быстрое инкрементальное чтение логов с FileShare.ReadWrite|Delete без блокировок и фризов UI.
    /// Структурирует строки под палитру Nordic Obsidian (приглушённые таймстемпы + цветные теги).
    /// </summary>
    public sealed class LogReaderService
    {
        private const int MaxStoredLines = 4000;
        private const long MaxInitialTailBytes = 256 * 1024;

        private static readonly Regex RxUnityStamp = new(@"^(?<date>\d{2}/\d{2}/\d{4})\s+(?<time>\d{2}:\d{2}:\d{2}):\s*(?<rest>.*)$", RegexOptions.Compiled);
        private static readonly Regex RxBracketStamp = new(@"^\[(?<time>\d{2}:\d{2}:\d{2})\]\s*(?<rest>.*)$", RegexOptions.Compiled);
        private static readonly Regex RxBepLine = new(@"^\[(?<lvl>Message|Info|Warning|Error|Fatal|Debug)\s*:\s*(?<src>[^\]]+)\]\s*(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxSyncTag = new(@"^\[(?<tag>INFO|OK|WARN|ERROR)\]\s*(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Brush BrushMsgDefault = Freeze(new SolidColorBrush(Color.FromRgb(0xD5, 0xDC, 0xE6)));
        private static readonly Brush BrushMsgMuted = Freeze(new SolidColorBrush(Color.FromRgb(0xA6, 0xB0, 0xC0)));
        private static readonly Brush BrushMsgWarn = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC5, 0x7C)));
        private static readonly Brush BrushMsgError = Freeze(new SolidColorBrush(Color.FromRgb(0xEC, 0x93, 0x93)));
        private static readonly Brush BrushMsgCommand = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xC4, 0x7C)));

        private static readonly Brush BrushTagInfo = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));
        private static readonly Brush BrushTagJoin = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)));
        private static readonly Brush BrushTagSave = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0x9A, 0x49)));
        private static readonly Brush BrushTagWarn = Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0x9F, 0x3E)));
        private static readonly Brush BrushTagError = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x5B, 0x5B)));
        private static readonly Brush BrushTagBepInEx = Freeze(new SolidColorBrush(Color.FromRgb(0x63, 0xB3, 0xCE)));
        private static readonly Brush BrushTagCmd = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xAD, 0x5E)));

        private string _currentPath = "";
        private long _lastOffset;
        private readonly List<LogLineItem> _buffer = new();

        public IReadOnlyList<LogLineItem> AllLines => _buffer;

        private static Brush Freeze(SolidColorBrush b)
        {
            b.Freeze();
            return b;
        }

        public void SwitchSource(string filePath)
        {
            _currentPath = filePath ?? "";
            _lastOffset = 0;
            _buffer.Clear();
            Poll(out _);
        }

        public void ClearView()
        {
            _buffer.Clear();
        }

        public void AppendConsoleEntry(string text, bool isError = false)
        {
            string stamp = $"[{DateTime.Now:HH:mm:ss}] ";
            string body = text;
            var m = RxBracketStamp.Match(text);
            if (m.Success)
            {
                stamp = $"[{m.Groups["time"].Value}] ";
                body = m.Groups["rest"].Value;
            }

            _buffer.Add(new LogLineItem
            {
                Level = isError ? "Error" : "Command",
                Text = text,
                Timestamp = stamp,
                Tag = isError ? "[ERROR] " : "[CMD] ",
                Message = body,
                TagBrush = isError ? BrushTagError : BrushTagCmd,
                MessageBrush = isError ? BrushMsgError : BrushMsgCommand
            });
            TrimBuffer();
        }

        /// <summary>
        /// Дочитывает новые строки из текущего файла лога. Возвращает true, если буфер обновился.
        /// </summary>
        public bool Poll(out bool resetOccurred)
        {
            resetOccurred = false;
            if (string.IsNullOrEmpty(_currentPath) || !File.Exists(_currentPath))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(_currentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long fileLen = fs.Length;

                // Если файл был перезаписан (уменьшился), начинаем заново
                if (fileLen < _lastOffset)
                {
                    _lastOffset = 0;
                    _buffer.Clear();
                    resetOccurred = true;
                }

                if (fileLen == _lastOffset)
                {
                    return false;
                }

                // При первом чтении крупного файла читаем только последние 256 КБ
                bool skippedHead = false;
                if (_lastOffset == 0 && fileLen > MaxInitialTailBytes)
                {
                    fs.Seek(fileLen - MaxInitialTailBytes, SeekOrigin.Begin);
                    skippedHead = true;
                }
                else
                {
                    fs.Seek(_lastOffset, SeekOrigin.Begin);
                }

                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);
                if (skippedHead)
                {
                    sr.ReadLine();
                }

                int added = 0;
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    _buffer.Add(ClassifyLine(line));
                    added++;
                }

                _lastOffset = fs.Position;
                if (added > 0)
                {
                    TrimBuffer();
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void TrimBuffer()
        {
            if (_buffer.Count > MaxStoredLines)
            {
                _buffer.RemoveRange(0, _buffer.Count - MaxStoredLines);
            }
        }

        public static LogLineItem ClassifyLine(string line)
        {
            string timestamp = "";
            string body = line;

            // 1. Извлекаем таймстемп Unity (MM/dd/yyyy HH:mm:ss:) или [HH:mm:ss]
            var mUnity = RxUnityStamp.Match(line);
            if (mUnity.Success)
            {
                timestamp = $"[{mUnity.Groups["time"].Value}] ";
                body = mUnity.Groups["rest"].Value;
            }
            else
            {
                var mBracket = RxBracketStamp.Match(line);
                if (mBracket.Success)
                {
                    timestamp = $"[{mBracket.Groups["time"].Value}] ";
                    body = mBracket.Groups["rest"].Value;
                }
            }

            // 1.5. Штатный шум безголового Unity (-batchmode -nographics) не является ошибкой
            if (DiagnosticsService.IsNoisyHeadlessUnityError(line))
            {
                return new LogLineItem
                {
                    Level = "Info",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[INFO] ",
                    Message = body,
                    TagBrush = BrushTagInfo,
                    MessageBrush = BrushMsgMuted
                };
            }

            // 2. BepInEx формат: [Level : Source] Message
            var mBep = RxBepLine.Match(body);
            if (mBep.Success)
            {
                string lvl = mBep.Groups["lvl"].Value;
                string src = mBep.Groups["src"].Value.Trim();
                string rest = mBep.Groups["rest"].Value;

                if (lvl.Equals("Error", StringComparison.OrdinalIgnoreCase) || lvl.Equals("Fatal", StringComparison.OrdinalIgnoreCase))
                {
                    return new LogLineItem
                    {
                        Level = "Error",
                        Text = line,
                        Timestamp = timestamp,
                        Tag = "[ERROR] ",
                        Message = $"{src}: {rest}",
                        TagBrush = BrushTagError,
                        MessageBrush = BrushMsgError
                    };
                }
                if (lvl.Equals("Warning", StringComparison.OrdinalIgnoreCase))
                {
                    return new LogLineItem
                    {
                        Level = "Warning",
                        Text = line,
                        Timestamp = timestamp,
                        Tag = "[WARN] ",
                        Message = $"{src}: {rest}",
                        TagBrush = BrushTagWarn,
                        MessageBrush = BrushMsgWarn
                    };
                }
                return new LogLineItem
                {
                    Level = "BepInEx",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[BEPINEX] ",
                    Message = $"{src}: {rest}",
                    TagBrush = BrushTagBepInEx,
                    MessageBrush = BrushMsgDefault
                };
            }

            // 3. Формат sync_mods.ps1: [INFO] / [OK] / [WARN] / [ERROR]
            var mSync = RxSyncTag.Match(body);
            if (mSync.Success)
            {
                string t = mSync.Groups["tag"].Value.ToUpperInvariant();
                string rest = mSync.Groups["rest"].Value;
                return t switch
                {
                    "ERROR" => new LogLineItem { Level = "Error", Text = line, Timestamp = timestamp, Tag = "[ERROR] ", Message = rest, TagBrush = BrushTagError, MessageBrush = BrushMsgError },
                    "WARN" => new LogLineItem { Level = "Warning", Text = line, Timestamp = timestamp, Tag = "[WARN] ", Message = rest, TagBrush = BrushTagWarn, MessageBrush = BrushMsgWarn },
                    "OK" => new LogLineItem { Level = "BepInEx", Text = line, Timestamp = timestamp, Tag = "[OK] ", Message = rest, TagBrush = BrushTagJoin, MessageBrush = BrushMsgDefault },
                    _ => new LogLineItem { Level = "Info", Text = line, Timestamp = timestamp, Tag = "[INFO] ", Message = rest, TagBrush = BrushTagInfo, MessageBrush = BrushMsgDefault }
                };
            }

            // 4. Семантическая классификация строк сервера Valheim
            if (body.Contains("[Error", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("[Fatal", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Exception:", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase))
            {
                return new LogLineItem
                {
                    Level = "Error",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[ERROR] ",
                    Message = body,
                    TagBrush = BrushTagError,
                    MessageBrush = BrushMsgError
                };
            }

            if (body.Contains("[Warning", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Warning:", StringComparison.OrdinalIgnoreCase))
            {
                return new LogLineItem
                {
                    Level = "Warning",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[WARN] ",
                    Message = body,
                    TagBrush = BrushTagWarn,
                    MessageBrush = BrushMsgWarn
                };
            }

            if (body.Contains("Got connection SteamID", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Got character ZDOID from", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Closing socket ", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("RPC_Disconnect", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Kicking ", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Banning ", StringComparison.OrdinalIgnoreCase))
            {
                return new LogLineItem
                {
                    Level = "Player",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[JOIN] ",
                    Message = body,
                    TagBrush = BrushTagJoin,
                    MessageBrush = BrushMsgDefault
                };
            }

            bool isTechNoise = DiagnosticsService.IsTechnicalUnityLogNoise(line);

            if (body.Contains("World save", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("World saved", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("SaveWorld", StringComparison.OrdinalIgnoreCase))
            {
                return new LogLineItem
                {
                    Level = "Save",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[SAVE] ",
                    Message = body,
                    TagBrush = BrushTagSave,
                    MessageBrush = BrushMsgDefault,
                    IsTechnicalNoise = isTechNoise
                };
            }

            if (body.Contains("BepInEx", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("ValheimPanelBridge", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("Chainloader", StringComparison.OrdinalIgnoreCase))
            {
                return new LogLineItem
                {
                    Level = "BepInEx",
                    Text = line,
                    Timestamp = timestamp,
                    Tag = "[BEPINEX] ",
                    Message = body,
                    TagBrush = BrushTagBepInEx,
                    MessageBrush = BrushMsgDefault,
                    IsTechnicalNoise = isTechNoise
                };
            }

            return new LogLineItem
            {
                Level = "Info",
                Text = line,
                Timestamp = timestamp,
                Tag = string.IsNullOrEmpty(timestamp) ? "" : "[INFO] ",
                Message = body,
                TagBrush = BrushTagInfo,
                MessageBrush = string.IsNullOrEmpty(timestamp) ? BrushMsgMuted : BrushMsgDefault,
                IsTechnicalNoise = isTechNoise
            };
        }
    }
}
