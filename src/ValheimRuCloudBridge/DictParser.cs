using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Компактный парсер плоских словарей переводов (.json и .yml/.yaml) без внешних зависимостей.
    /// </summary>
    internal static class DictParser
    {
        public static Dictionary<string, string> ParseJsonDictionary(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text))
            {
                return result;
            }

            int pos = 0;
            SkipBomAndWhitespace(text, ref pos);
            if (pos >= text.Length || text[pos] != '{')
            {
                return result;
            }

            pos++;
            while (pos < text.Length)
            {
                SkipWhitespace(text, ref pos);
                if (pos >= text.Length)
                {
                    break;
                }

                if (text[pos] == '}')
                {
                    break;
                }

                if (text[pos] == ',')
                {
                    pos++;
                    continue;
                }

                if (text[pos] != '"')
                {
                    break;
                }

                string key = ReadJsonString(text, ref pos);
                SkipWhitespace(text, ref pos);
                if (pos >= text.Length || text[pos] != ':')
                {
                    break;
                }

                pos++;
                SkipWhitespace(text, ref pos);
                if (pos >= text.Length)
                {
                    break;
                }

                if (text[pos] == '"')
                {
                    string val = ReadJsonString(text, ref pos);
                    AddNormalized(result, key, val);
                }
                else
                {
                    SkipJsonValue(text, ref pos);
                }
            }

            return result;
        }

        public static Dictionary<string, string> ParseYamlDictionary(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text))
            {
                return result;
            }

            string clean = text;
            if (clean.Length > 0 && clean[0] == '\uFEFF')
            {
                clean = clean.Substring(1);
            }

            string[] lines = clean.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                string trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    continue;
                }

                if (trimmed == "---" || trimmed == "...")
                {
                    continue;
                }

                // Пропускаем вложенные секции с отступом, берём только плоские ключи верхнего уровня
                if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t'))
                {
                    continue;
                }

                int colon = FindYamlSeparator(raw);
                if (colon <= 0)
                {
                    continue;
                }

                string key = UnquoteKey(raw.Substring(0, colon).Trim());
                string valRaw = raw.Substring(colon + 1).Trim();
                if (string.IsNullOrEmpty(key) || valRaw == "|" || valRaw == ">" || valRaw == "|-" || valRaw == ">-")
                {
                    continue;
                }

                string val = ParseYamlScalar(valRaw);
                if (val != null)
                {
                    AddNormalized(result, key, val);
                }
            }

            return result;
        }

        private static void AddNormalized(Dictionary<string, string> target, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key) || value == null)
            {
                return;
            }

            string cleanKey = key.Trim();
            if (cleanKey.StartsWith("$", StringComparison.Ordinal))
            {
                cleanKey = cleanKey.Substring(1);
            }

            if (cleanKey.Length > 0)
            {
                target[cleanKey] = value;
            }
        }

        private static void SkipBomAndWhitespace(string s, ref int pos)
        {
            if (pos < s.Length && s[pos] == '\uFEFF')
            {
                pos++;
            }

            SkipWhitespace(s, ref pos);
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    pos++;
                }
                else
                {
                    break;
                }
            }
        }

        private static string ReadJsonString(string s, ref int pos)
        {
            var sb = new StringBuilder();
            pos++; // пропускаем открывающую кавычку
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                {
                    break;
                }

                if (c == '\\' && pos < s.Length)
                {
                    char esc = s[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 <= s.Length)
                            {
                                string hex = s.Substring(pos, 4);
                                int code;
                                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                {
                                    sb.Append((char)code);
                                }

                                pos += 4;
                            }
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private static void SkipJsonValue(string s, ref int pos)
        {
            int depth = 0;
            bool inString = false;
            while (pos < s.Length)
            {
                char c = s[pos];
                if (inString)
                {
                    if (c == '\\')
                    {
                        pos += 2;
                        continue;
                    }

                    if (c == '"')
                    {
                        inString = false;
                    }
                }
                else
                {
                    if (c == '"')
                    {
                        inString = true;
                    }
                    else if (c == '{' || c == '[')
                    {
                        depth++;
                    }
                    else if (c == '}' || c == ']')
                    {
                        if (depth == 0)
                        {
                            break;
                        }

                        depth--;
                    }
                    else if (c == ',' && depth == 0)
                    {
                        break;
                    }
                }

                pos++;
            }
        }

        private static int FindYamlSeparator(string line)
        {
            bool inSingle = false;
            bool inDouble = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inDouble)
                {
                    if (c == '\\')
                    {
                        i++;
                    }
                    else if (c == '"')
                    {
                        inDouble = false;
                    }
                }
                else if (inSingle)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '\'')
                        {
                            i++;
                        }
                        else
                        {
                            inSingle = false;
                        }
                    }
                }
                else
                {
                    if (c == '"')
                    {
                        inDouble = true;
                    }
                    else if (c == '\'')
                    {
                        inSingle = true;
                    }
                    else if (c == ':')
                    {
                        if (i + 1 >= line.Length || line[i + 1] == ' ' || line[i + 1] == '\t')
                        {
                            return i;
                        }
                    }
                }
            }

            return -1;
        }

        private static string UnquoteKey(string key)
        {
            if (key.Length >= 2)
            {
                if (key[0] == '"' && key[key.Length - 1] == '"')
                {
                    int pos = 0;
                    return ReadJsonString(key, ref pos);
                }

                if (key[0] == '\'' && key[key.Length - 1] == '\'')
                {
                    return key.Substring(1, key.Length - 2).Replace("''", "'");
                }
            }

            return key;
        }

        private static string ParseYamlScalar(string raw)
        {
            if (raw.Length == 0)
            {
                return string.Empty;
            }

            if (raw[0] == '"')
            {
                int pos = 0;
                return ReadJsonString(raw, ref pos);
            }

            if (raw[0] == '\'')
            {
                var sb = new StringBuilder();
                int i = 1;
                while (i < raw.Length)
                {
                    char c = raw[i++];
                    if (c == '\'')
                    {
                        if (i < raw.Length && raw[i] == '\'')
                        {
                            sb.Append('\'');
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }

                return sb.ToString();
            }

            // Отрезаем inline-комментарий, если перед # есть пробел
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '#' && i > 0 && (raw[i - 1] == ' ' || raw[i - 1] == '\t'))
                {
                    return raw.Substring(0, i).TrimEnd();
                }
            }

            return raw;
        }
    }
}
