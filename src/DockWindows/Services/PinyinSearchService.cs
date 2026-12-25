using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using DockWindows.Native;

namespace DockWindows.Services;

public static class PinyinSearchService
{
    private const uint CodePageGbk = 936;
    private const int MaxCacheEntries = 4096;

    private readonly record struct SearchToken(char RawLower, string[] Readings, bool IsHanzi);

    private static readonly ConcurrentDictionary<string, SearchToken[]> TokenCache = new(StringComparer.Ordinal);
    private static readonly CompareInfo ZhCnCompare = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly Lazy<(string MinChar, string Pinyin)[]> IcuAnchors = new(BuildIcuAnchors);

    private static readonly Dictionary<char, string[]> SpecialReadings = new()
    {
        // Common polyphones
        ['乐'] = ["le", "yue"],
        ['重'] = ["zhong", "chong"],
        ['长'] = ["chang", "zhang"],
        ['行'] = ["xing", "hang"],
        ['调'] = ["tiao", "diao"],
        ['传'] = ["chuan", "zhuan"],
        ['藏'] = ["cang", "zang"],
        ['度'] = ["du", "duo"],
        ['和'] = ["he", "huo"],
        ['卡'] = ["ka", "qia"],
        ['解'] = ["jie", "xie"],
        ['校'] = ["xiao", "jiao"],
        ['奇'] = ["qi", "ji"],
        ['着'] = ["zhe", "zhao", "zhuo"],
        ['差'] = ["cha", "chai"],
        ['觉'] = ["jue", "jiao"],
        ['省'] = ["sheng", "xing"],
        ['弹'] = ["tan", "dan"],
        ['屏'] = ["ping", "bing"],
        ['率'] = ["lv", "lu", "shuai"],
        ['秘'] = ["mi", "bi"],
        ['单'] = ["dan", "shan"],
        ['区'] = ["qu", "ou"],
        ['参'] = ["can", "shen"],
        ['朝'] = ["chao", "zhao"],
        ['称'] = ["cheng", "chen"],
        ['降'] = ["jiang", "xiang"],
        ['角'] = ["jiao", "jue"],
        ['圈'] = ["quan", "juan"],
        ['塞'] = ["sai", "se"],
        ['盛'] = ["sheng", "cheng"],
        ['宿'] = ["su", "xiu"],
        ['厦'] = ["sha", "xia"],
        ['系'] = ["xi", "ji"],
        ['血'] = ["xue", "xie"],
        ['模'] = ["mo", "mu"],
        ['露'] = ["lu", "lou"],
        ['薄'] = ["bao", "bo"],
        ['泊'] = ["bo", "po"],
        ['埋'] = ["mai", "man"],
        ['给'] = ["gei", "ji"],
        ['爪'] = ["zhua", "zhao"],
        ['壳'] = ["ke", "qiao"],
        ['炮'] = ["pao", "bao"],
        ['曾'] = ["ceng", "zeng"],
        ['乘'] = ["cheng", "sheng"],
        ['仇'] = ["chou", "qiu"],
        ['畜'] = ["chu", "xu"],
        ['攒'] = ["zan", "cuan"],
        ['都'] = ["dou", "du"],
        ['阿'] = ["a", "e"],
        ['便'] = ["bian", "pian"],
        ['车'] = ["che", "ju"],
        ['得'] = ["de", "dei"],
        ['地'] = ["di", "de"],
        ['还'] = ["hai", "huan"],
        ['会'] = ["hui", "kuai"],
        ['落'] = ["luo", "la"],
        ['没'] = ["mei", "mo"],
        ['强'] = ["qiang", "jiang"],
        ['色'] = ["se", "shai"],
        ['什'] = ["shen", "shi"],
        ['识'] = ["shi", "zhi"],
        ['似'] = ["si", "shi"],
        ['提'] = ["ti", "di"],
        ['择'] = ["ze", "zhai"],
        ['折'] = ["zhe", "she"],
        ['卜'] = ["bu", "bo"],

        // Common GB2312 Level-2 / GBK app & brand Hanzi
        ['喵'] = ["miao"],
        ['哔'] = ["bi"],
        ['哩'] = ["li"],
        ['曜'] = ["yao"],
        ['哒'] = ["da"],
        ['喔'] = ["wo", "o"],
        ['咚'] = ["dong"],
        ['嘟'] = ["du"],
        ['噜'] = ["lu"],
        ['嗷'] = ["ao"],
        ['咪'] = ["mi"],
        ['咧'] = ["lie"],
        ['呗'] = ["bei"],
        ['咦'] = ["yi"],
        ['嗯'] = ["en"],
        ['吒'] = ["zha"],
        ['炫'] = ["xuan"],
        ['宸'] = ["chen"],
        ['睿'] = ["rui"],
        ['轩'] = ["xuan"],
        ['鲲'] = ["kun"],
        ['鹭'] = ["lu"],
        ['麒'] = ["qi"],
        ['麟'] = ["lin"],
        ['琥'] = ["hu"],
        ['珀'] = ["po"],
        ['琉'] = ["liu"],
        ['翡'] = ["fei"],
        ['翠'] = ["cui"],
        ['桦'] = ["hua"],
        ['榕'] = ["rong"],
        ['弈'] = ["yi"],
        ['奕'] = ["yi"],
        ['皓'] = ["hao"],
        ['昊'] = ["hao"],
        ['昕'] = ["xin"],
        ['晟'] = ["sheng", "cheng"],
        ['昱'] = ["yu"],
        ['铠'] = ["kai"],
        ['铮'] = ["zheng"],
        ['钰'] = ["yu"],
        ['鑫'] = ["xin"],
        ['淼'] = ["miao"],
        ['焱'] = ["yan"],
        ['垚'] = ["yao"],
        ['喆'] = ["zhe"],
        ['茗'] = ["ming"],
        ['祺'] = ["qi"],
        ['禅'] = ["chan", "shan"],
        ['柚'] = ["you"],
        ['柠'] = ["ning"],
        ['檬'] = ["meng"],
        ['橘'] = ["ju"],
        ['莓'] = ["mei"],
        ['撸'] = ["lu"],
        ['怼'] = ["dui"],
        ['囧'] = ["jiong"],
        ['岚'] = ["lan"],
        ['汐'] = ["xi"],
        ['鸢'] = ["yuan"],
        ['穹'] = ["qiong"],
        ['凛'] = ["lin"],
        ['绯'] = ["fei"],
        ['烬'] = ["jin"],
        ['枭'] = ["xiao"],
        ['胧'] = ["long"],
        ['钛'] = ["tai"],
        ['钴'] = ["gu"],
        ['璀'] = ["cui"],
        ['璨'] = ["can"],
        ['萌'] = ["meng"]
    };

    // Verified 397-entry GB2312 Level-1 (0xB0A1–0xD7F9) sorted Pinyin boundary table.
    private static readonly (ushort Code, string Pinyin)[] Gb2312Table =
    [
        (0xB0A1, "a"), (0xB0A3, "ai"), (0xB0B0, "an"), (0xB0B9, "ang"), (0xB0BC, "ao"),
        (0xB0C5, "ba"), (0xB0D7, "bai"), (0xB0DF, "ban"), (0xB0EE, "bang"), (0xB0FA, "bao"),
        (0xB1AD, "bei"), (0xB1BC, "ben"), (0xB1C0, "beng"), (0xB1C6, "bi"), (0xB1DE, "bian"),
        (0xB1EA, "biao"), (0xB1EE, "bie"), (0xB1F2, "bin"), (0xB1F8, "bing"), (0xB2A3, "bo"),
        (0xB2B6, "bu"),
        (0xB2C1, "ca"), (0xB2C2, "cai"), (0xB2CD, "can"), (0xB2D4, "cang"), (0xB2D9, "cao"),
        (0xB2DE, "ce"), (0xB2E3, "ceng"), (0xB2E5, "cha"), (0xB2F0, "chai"), (0xB2F3, "chan"),
        (0xB2FD, "chang"), (0xB3AC, "chao"), (0xB3B5, "che"), (0xB3BB, "chen"), (0xB3C5, "cheng"),
        (0xB3D4, "chi"), (0xB3E4, "chong"), (0xB3E9, "chou"), (0xB3F5, "chu"), (0xB4A7, "chuai"),
        (0xB4A8, "chuan"), (0xB4AF, "chuang"), (0xB4B5, "chui"), (0xB4BA, "chun"), (0xB4C1, "chuo"),
        (0xB4C3, "ci"), (0xB4CF, "cong"), (0xB4D5, "cou"), (0xB4D6, "cu"), (0xB4DA, "cuan"),
        (0xB4DD, "cui"), (0xB4E5, "cun"), (0xB4E8, "cuo"),
        (0xB4EE, "da"), (0xB4F4, "dai"), (0xB5A2, "dan"), (0xB5B1, "dang"), (0xB5B6, "dao"),
        (0xB5C2, "de"), (0xB5C5, "deng"), (0xB5CC, "di"), (0xB5DF, "dian"), (0xB5EF, "diao"),
        (0xB5F8, "die"), (0xB6A1, "ding"), (0xB6AA, "diu"), (0xB6AB, "dong"), (0xB6B5, "dou"),
        (0xB6BC, "du"), (0xB6CB, "duan"), (0xB6D1, "dui"), (0xB6D5, "dun"), (0xB6DE, "duo"),
        (0xB6EA, "e"), (0xB6F7, "en"), (0xB6F8, "er"),
        (0xB7A2, "fa"), (0xB7AA, "fan"), (0xB7BB, "fang"), (0xB7C6, "fei"), (0xB7D2, "fen"),
        (0xB7E1, "feng"), (0xB7F0, "fo"), (0xB7F1, "fou"), (0xB7F2, "fu"),
        (0xB8C1, "ga"), (0xB8C3, "gai"), (0xB8C9, "gan"), (0xB8D4, "gang"), (0xB8DD, "gao"),
        (0xB8E7, "ge"), (0xB8F8, "gei"), (0xB8F9, "gen"), (0xB8FB, "geng"), (0xB9A4, "gong"),
        (0xB9B3, "gou"), (0xB9BC, "gu"), (0xB9CE, "gua"), (0xB9D4, "guai"), (0xB9D7, "guan"),
        (0xB9E2, "guang"), (0xB9E5, "gui"), (0xB9F5, "gun"), (0xB9F8, "guo"),
        (0xB9FE, "ha"), (0xBAA1, "hai"), (0xBAA8, "han"), (0xBABB, "hang"), (0xBABE, "hao"),
        (0xBAC7, "he"), (0xBAD9, "hei"), (0xBADB, "hen"), (0xBADF, "heng"), (0xBAE4, "hong"),
        (0xBAED, "hou"), (0xBAF4, "hu"), (0xBBA8, "hua"), (0xBBB1, "huai"), (0xBBB6, "huan"),
        (0xBBC4, "huang"), (0xBBD2, "hui"), (0xBBE7, "hun"), (0xBBED, "huo"),
        (0xBBF7, "ji"), (0xBCCE, "jia"), (0xBCDF, "jian"), (0xBDA9, "jiang"), (0xBDB6, "jiao"),
        (0xBDD2, "jie"), (0xBDED, "jin"), (0xBEA3, "jing"), (0xBEBC, "jiong"), (0xBEBE, "jiu"),
        (0xBECF, "ju"), (0xBEE8, "juan"), (0xBEEF, "jue"), (0xBEF9, "jun"),
        (0xBFA6, "ka"), (0xBFAA, "kai"), (0xBFAF, "kan"), (0xBFB5, "kang"), (0xBFBC, "kao"),
        (0xBFC0, "ke"), (0xBFCF, "ken"), (0xBFD3, "keng"), (0xBFD5, "kong"), (0xBFD9, "kou"),
        (0xBFDD, "ku"), (0xBFE4, "kua"), (0xBFE9, "kuai"), (0xBFED, "kuan"), (0xBFEF, "kuang"),
        (0xBFF7, "kui"), (0xC0A4, "kun"), (0xC0A8, "kuo"),
        (0xC0AC, "la"), (0xC0B3, "lai"), (0xC0B6, "lan"), (0xC0C5, "lang"), (0xC0CC, "lao"),
        (0xC0D5, "le"), (0xC0D7, "lei"), (0xC0E2, "leng"), (0xC0E5, "li"), (0xC1A9, "lia"),
        (0xC1AA, "lian"), (0xC1B8, "liang"), (0xC1C3, "liao"), (0xC1D0, "lie"), (0xC1D5, "lin"),
        (0xC1E1, "ling"), (0xC1EF, "liu"), (0xC1FA, "long"), (0xC2A5, "lou"), (0xC2AB, "lu"),
        (0xC2BF, "lv"), (0xC2CD, "luan"), (0xC2D3, "lue"), (0xC2D5, "lun"), (0xC2DC, "luo"),
        (0xC2E8, "ma"), (0xC2F1, "mai"), (0xC2F7, "man"), (0xC3A2, "mang"), (0xC3A8, "mao"),
        (0xC3B4, "me"), (0xC3B5, "mei"), (0xC3C5, "men"), (0xC3C8, "meng"), (0xC3D0, "mi"),
        (0xC3DE, "mian"), (0xC3E7, "miao"), (0xC3EF, "mie"), (0xC3F1, "min"), (0xC3F7, "ming"),
        (0xC3FD, "miu"), (0xC3FE, "mo"), (0xC4B1, "mou"), (0xC4B4, "mu"),
        (0xC4C3, "na"), (0xC4CA, "nai"), (0xC4CF, "nan"), (0xC4D2, "nang"), (0xC4D3, "nao"),
        (0xC4D8, "ne"), (0xC4D9, "nei"), (0xC4DB, "nen"), (0xC4DC, "neng"), (0xC4DD, "ni"),
        (0xC4E8, "nian"), (0xC4EF, "niang"), (0xC4F1, "niao"), (0xC4F3, "nie"), (0xC4FA, "nin"),
        (0xC4FB, "ning"), (0xC5A3, "niu"), (0xC5A7, "nong"), (0xC5AB, "nu"), (0xC5AE, "nv"),
        (0xC5AF, "nuan"), (0xC5B0, "nue"), (0xC5B2, "nuo"),
        (0xC5B6, "o"), (0xC5B7, "ou"),
        (0xC5BE, "pa"), (0xC5C4, "pai"), (0xC5CA, "pan"), (0xC5D2, "pang"), (0xC5D7, "pao"),
        (0xC5DE, "pei"), (0xC5E7, "pen"), (0xC5E9, "peng"), (0xC5F7, "pi"), (0xC6AA, "pian"),
        (0xC6AE, "piao"), (0xC6B2, "pie"), (0xC6B4, "pin"), (0xC6B9, "ping"), (0xC6C2, "po"),
        (0xC6CA, "pou"), (0xC6CB, "pu"),
        (0xC6DA, "qi"), (0xC6FE, "qia"), (0xC7A3, "qian"), (0xC7B9, "qiang"), (0xC7C1, "qiao"),
        (0xC7D0, "qie"), (0xC7D5, "qin"), (0xC7E0, "qing"), (0xC7ED, "qiong"), (0xC7EF, "qiu"),
        (0xC7F7, "qu"), (0xC8A6, "quan"), (0xC8B1, "que"), (0xC8B9, "qun"),
        (0xC8BB, "ran"), (0xC8BF, "rang"), (0xC8C4, "rao"), (0xC8C7, "re"), (0xC8C9, "ren"),
        (0xC8D3, "reng"), (0xC8D5, "ri"), (0xC8D6, "rong"), (0xC8E0, "rou"), (0xC8E3, "ru"),
        (0xC8ED, "ruan"), (0xC8EF, "rui"), (0xC8F2, "run"), (0xC8F4, "ruo"),
        (0xC8F6, "sa"), (0xC8F9, "sai"), (0xC8FD, "san"), (0xC9A3, "sang"), (0xC9A6, "sao"),
        (0xC9AA, "se"), (0xC9AD, "sen"), (0xC9AE, "seng"), (0xC9AF, "sha"), (0xC9B8, "shai"),
        (0xC9BA, "shan"), (0xC9CA, "shang"), (0xC9D2, "shao"), (0xC9DD, "she"), (0xC9E9, "shen"),
        (0xC9F9, "sheng"), (0xCAA6, "shi"), (0xCAD5, "shou"), (0xCADF, "shu"), (0xCBA2, "shua"),
        (0xCBA4, "shuai"), (0xCBA8, "shuan"), (0xCBAA, "shuang"), (0xCBAD, "shui"), (0xCBB1, "shun"),
        (0xCBB5, "shuo"), (0xCBB9, "si"), (0xCBC9, "song"), (0xCBD1, "sou"), (0xCBD5, "su"),
        (0xCBE1, "suan"), (0xCBE4, "sui"), (0xCBEF, "sun"), (0xCBF2, "suo"),
        (0xCBFA, "ta"), (0xCCA5, "tai"), (0xCCAE, "tan"), (0xCCC0, "tang"), (0xCCCD, "tao"),
        (0xCCD8, "te"), (0xCCD9, "teng"), (0xCCDD, "ti"), (0xCCEC, "tian"), (0xCCF4, "tiao"),
        (0xCCF9, "tie"), (0xCCFC, "ting"), (0xCDA8, "tong"), (0xCDB5, "tou"), (0xCDB9, "tu"),
        (0xCDC4, "tuan"), (0xCDC6, "tui"), (0xCDCC, "tun"), (0xCDCF, "tuo"),
        (0xCDDA, "wa"), (0xCDE1, "wai"), (0xCDE3, "wan"), (0xCDF4, "wang"), (0xCDFE, "wei"),
        (0xCEC1, "wen"), (0xCECB, "weng"), (0xCECE, "wo"), (0xCED7, "wu"),
        (0xCEF4, "xi"), (0xCFB9, "xia"), (0xCFC6, "xian"), (0xCFE0, "xiang"), (0xCFF4, "xiao"),
        (0xD0A8, "xie"), (0xD0BD, "xin"), (0xD0C7, "xing"), (0xD0D6, "xiong"), (0xD0DD, "xiu"),
        (0xD0E6, "xu"), (0xD0F9, "xuan"), (0xD1A5, "xue"), (0xD1AB, "xun"),
        (0xD1B9, "ya"), (0xD1C9, "yan"), (0xD1EA, "yang"), (0xD1FB, "yao"), (0xD2AC, "ye"),
        (0xD2BB, "yi"), (0xD2F0, "yin"), (0xD3A2, "ying"), (0xD3B4, "yo"), (0xD3B5, "yong"),
        (0xD3C4, "you"), (0xD3D9, "yu"), (0xD4A7, "yuan"), (0xD4BB, "yue"), (0xD4C5, "yun"),
        (0xD4D1, "za"), (0xD4D4, "zai"), (0xD4DB, "zan"), (0xD4DF, "zang"), (0xD4E2, "zao"),
        (0xD4F0, "ze"), (0xD4F4, "zei"), (0xD4F5, "zen"), (0xD4F6, "zeng"), (0xD4FA, "zha"),
        (0xD5AA, "zhai"), (0xD5B0, "zhan"), (0xD5C1, "zhang"), (0xD5D0, "zhao"), (0xD5DA, "zhe"),
        (0xD5E4, "zhen"), (0xD5F4, "zheng"), (0xD6A5, "zhi"), (0xD6D0, "zhong"), (0xD6DB, "zhou"),
        (0xD6E9, "zhu"), (0xD7A5, "zhua"), (0xD7A7, "zhuai"), (0xD7A8, "zhuan"), (0xD7AE, "zhuang"),
        (0xD7B5, "zhui"), (0xD7BB, "zhun"), (0xD7BD, "zhuo"), (0xD7C8, "zi"), (0xD7D7, "zong"),
        (0xD7DE, "zou"), (0xD7E2, "zu"), (0xD7EA, "zuan"), (0xD7EC, "zui"), (0xD7F0, "zun"),
        (0xD7F2, "zuo")
    ];

    public static bool MatchesAnyField(string? query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }
        foreach (string? field in fields)
        {
            if (MatchesQuery(field, query))
            {
                return true;
            }
        }
        return false;
    }

    private static readonly (string Keyword, string[] Aliases)[] AliasRules =
    [
        ("chrome", ["谷歌", "谷歌浏览器"]),
        ("firefox", ["火狐", "火狐浏览器"]),
        ("edge", ["微软浏览器"]),
        ("valorant", ["无畏契约", "瓦罗兰特"]),
        ("visual studio code", ["vscode"])
    ];

    public static bool MatchesQuery(string? candidateText, string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return true;
        }
        if (string.IsNullOrEmpty(candidateText))
        {
            return false;
        }

        if (MatchesDirectOrPinyin(candidateText, rawQuery))
        {
            return true;
        }

        string lower = candidateText.ToLowerInvariant();
        foreach (var (keyword, aliases) in AliasRules)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal))
            {
                foreach (string alias in aliases)
                {
                    if (MatchesDirectOrPinyin(alias, rawQuery))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool MatchesDirectOrPinyin(string candidateText, string rawQuery)
    {
        if (candidateText.Contains(rawQuery.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string normQuery = NormalizeQuery(rawQuery);
        if (normQuery.Length == 0)
        {
            return false;
        }

        SearchToken[] tokens = GetTokens(candidateText);
        if (tokens.Length == 0)
        {
            return false;
        }

        int stride = normQuery.Length + 1;
        int totalSize = (tokens.Length + 1) * stride;
        bool[] failed = ArrayPool<bool>.Shared.Rent(totalSize);
        Array.Clear(failed, 0, totalSize);
        try
        {
            for (int startTi = 0; startTi < tokens.Length; startTi++)
            {
                if (MatchFrom(tokens, startTi, normQuery, 0, failed, stride))
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(failed);
        }
    }

    public static string GetPrimaryFullPinyin(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(text.Length * 3);
        foreach (var token in GetTokens(text))
        {
            sb.Append(token.IsHanzi && token.Readings.Length > 0 ? token.Readings[0] : token.RawLower);
        }
        return sb.ToString();
    }

    public static string GetPrimaryInitials(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(text.Length);
        foreach (var token in GetTokens(text))
        {
            if (token.IsHanzi && token.Readings.Length > 0 && token.Readings[0].Length > 0)
            {
                sb.Append(token.Readings[0][0]);
            }
            else
            {
                sb.Append(token.RawLower);
            }
        }
        return sb.ToString();
    }

    private static bool MatchFrom(SearchToken[] tokens, int ti, string q, int qi, bool[] failed, int stride)
    {
        if (qi == q.Length)
        {
            return true;
        }
        if (ti == tokens.Length)
        {
            return false;
        }
        int cell = ti * stride + qi;
        if (failed[cell])
        {
            return false;
        }

        SearchToken token = tokens[ti];
        if (token.RawLower == q[qi] && MatchFrom(tokens, ti + 1, q, qi + 1, failed, stride))
        {
            return true;
        }

        if (token.IsHanzi)
        {
            ReadOnlySpan<char> rem = q.AsSpan(qi);
            foreach (string r in token.Readings)
            {
                if (rem.Length >= r.Length
                    && rem.StartsWith(r.AsSpan(), StringComparison.Ordinal)
                    && MatchFrom(tokens, ti + 1, q, qi + r.Length, failed, stride))
                {
                    return true;
                }

                if (rem.Length < r.Length && r.AsSpan().StartsWith(rem, StringComparison.Ordinal))
                {
                    return true;
                }

                if (r.Length > 1 && rem[0] == r[0] && MatchFrom(tokens, ti + 1, q, qi + 1, failed, stride))
                {
                    return true;
                }
            }
        }

        failed[cell] = true;
        return false;
    }

    private static string NormalizeQuery(string rawQuery)
    {
        var sb = new StringBuilder(rawQuery.Length);
        foreach (char c in rawQuery)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private static SearchToken[] GetTokens(string text)
    {
        if (TokenCache.TryGetValue(text, out var cached))
        {
            return cached;
        }

        var list = new List<SearchToken>(text.Length);
        foreach (char c in text)
        {
            if (IsCjkHanzi(c))
            {
                string[] readings = GetCharReadings(c);
                list.Add(new SearchToken(c, readings, readings.Length > 0));
            }
            else if (char.IsLetterOrDigit(c))
            {
                list.Add(new SearchToken(char.ToLowerInvariant(c), [], IsHanzi: false));
            }
        }

        var result = list.ToArray();
        if (TokenCache.Count > MaxCacheEntries)
        {
            TokenCache.Clear();
        }
        TokenCache[text] = result;
        return result;
    }

    private static bool IsCjkHanzi(char ch) => ch is >= '\u4E00' and <= '\u9FFF';

    private static string[] GetCharReadings(char ch)
    {
        // Layer 1: polyphones and common Level-2 / GBK app & brand characters
        if (SpecialReadings.TryGetValue(ch, out string[]? special))
        {
            return special;
        }

        // Layer 2: GB2312 Level-1 binary search via Win32 code page 936
        string? gb = LookupGb2312Syllable(ch);
        if (gb is not null)
        {
            return ExpandSyllable(gb);
        }

        // Layer 3: ICU zh-CN collation fallback for remaining CJK characters
        string? icu = LookupIcuSyllable(ch);
        return icu is not null ? ExpandSyllable(icu) : [];
    }

    private static string[] ExpandSyllable(string syllable) => syllable switch
    {
        "lv" => ["lv", "lu"],
        "nv" => ["nv", "nu"],
        "lue" => ["lue", "lve"],
        "nue" => ["nue", "nve"],
        _ => [syllable]
    };

    private static string? LookupGb2312Syllable(char ch)
    {
        char[] inBuf = [ch];
        byte[] outBuf = new byte[2];
        int byteCount = NativeMethods.WideCharToMultiByte(CodePageGbk, 0, inBuf, 1, outBuf, 2, 0, out bool usedDefault);
        if (byteCount != 2 || usedDefault)
        {
            return null;
        }

        ushort code = (ushort)((outBuf[0] << 8) | outBuf[1]);
        if (code is < 0xB0A1 or > 0xD7F9)
        {
            return null;
        }

        return BinarySearchGb2312(code);
    }

    private static string? BinarySearchGb2312(ushort code)
    {
        int lo = 0;
        int hi = Gb2312Table.Length - 1;
        int best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (Gb2312Table[mid].Code <= code)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best >= 0 ? Gb2312Table[best].Pinyin : null;
    }

    private static string? LookupIcuSyllable(char ch)
    {
        var anchors = IcuAnchors.Value;
        if (anchors.Length == 0)
        {
            return null;
        }

        string target = ch.ToString();
        int lo = 0;
        int hi = anchors.Length - 1;
        int best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            int cmp = ZhCnCompare.Compare(anchors[mid].MinChar, target, CompareOptions.None);
            if (cmp <= 0)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best >= 0 ? anchors[best].Pinyin : null;
    }

    private static (string MinChar, string Pinyin)[] BuildIcuAnchors()
    {
        var minBySyllable = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[] gbk = new byte[2];
        char[] unicode = new char[2];

        for (int b0 = 0xB0; b0 <= 0xD7; b0++)
        {
            for (int b1 = 0xA1; b1 <= 0xFE; b1++)
            {
                int code = (b0 << 8) | b1;
                if (code > 0xD7F9)
                {
                    break;
                }

                string? py = BinarySearchGb2312((ushort)code);
                if (py is null)
                {
                    continue;
                }

                gbk[0] = (byte)b0;
                gbk[1] = (byte)b1;
                int charCount = NativeMethods.MultiByteToWideChar(CodePageGbk, 0, gbk, 2, unicode, unicode.Length);
                if (charCount != 1 || !IsCjkHanzi(unicode[0]))
                {
                    continue;
                }

                string s = unicode[0].ToString();
                if (!minBySyllable.TryGetValue(py, out string? currentMin)
                    || ZhCnCompare.Compare(s, currentMin, CompareOptions.None) < 0)
                {
                    minBySyllable[py] = s;
                }
            }
        }

        var list = minBySyllable.Select(kv => (MinChar: kv.Value, Pinyin: kv.Key)).ToList();
        list.Sort((a, b) => ZhCnCompare.Compare(a.MinChar, b.MinChar, CompareOptions.None));
        return list.ToArray();
    }
}
