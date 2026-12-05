using System;
using System.Collections.Generic;
using System.Globalization;

namespace ApexHUD.Core.Telemetry;

public sealed class YamlDriverMeta
{
    public int CarIdx { get; set; } = -1;
    public string UserName { get; set; } = "";
    public string AbbrevName { get; set; } = "";
    public string CarNumber { get; set; } = "";
    public string CarScreenName { get; set; } = "";
    public string CarPath { get; set; } = "";
    public CarBrand Brand { get; set; } = CarBrand.Unknown;
    public int CarIsPaceCar { get; set; }
    public int IsSpectator { get; set; }
    public int CarClassId { get; set; }
    public string CarClassShortName { get; set; } = "CLASS";
    public string CarClassColorHex { get; set; } = "#F5A623";
    public float CarClassEstLapTime { get; set; }
    public string TeamName { get; set; } = "";
    public int UserId { get; set; }
    /// <summary>Team entry ID (team events); 0 in solo events.</summary>
    public int TeamId { get; set; }
    /// <summary>AI driver (offline / AI races).</summary>
    public bool IsAi { get; set; }
    /// <summary>0 = unknown (AI, hidden, not provided). Never substitute a made-up rating.</summary>
    public int IRating { get; set; }
    public string LicString { get; set; } = "";
    public string LicColorHex { get; set; } = "#6B7280";
}

public sealed class YamlSessionResult
{
    public int CarIdx { get; set; } = -1;
    public int Position { get; set; }
    public int ClassPosition { get; set; } // 0-based in iRacing YAML
    public float FastestTime { get; set; }
    public float LastTime { get; set; }
    public int LapsComplete { get; set; }

    // Race Control keys (docs/race-control/01 §3.1, SDK-22). Null = the key is absent or unreadable; a present value is
    // kept as iRacing wrote it (part of these fields is set only after the session, -1 included), never filtered.

    /// <summary>ResultsPositions Lap; null when absent.</summary>
    public int? Lap { get; set; }
    /// <summary>ResultsPositions Time, s; null when absent.</summary>
    public float? Time { get; set; }
    /// <summary>ResultsPositions FastestLap (lap number of the fastest lap); null when absent.</summary>
    public int? FastestLap { get; set; }
    /// <summary>ResultsPositions LapsDriven; null when absent.</summary>
    public float? LapsDriven { get; set; }
    /// <summary>ResultsPositions ReasonOutId; null when absent.</summary>
    public int? ReasonOutId { get; set; }
}

public sealed class YamlSessionMeta
{
    public string TrackDisplayName { get; set; } = "iRacing";
    /// <summary>0 = unknown.</summary>
    public float TrackLengthMeters { get; set; }
    public int TrackId { get; set; }
    public string TrackConfigName { get; set; } = "";
    public int SessionId { get; set; }
    public int SubSessionId { get; set; }
    /// <summary>WeekendInfo Official: iRacing counts results (and iRating / SR) of this event. False when unknown.</summary>
    public bool IsOfficial { get; set; }
    /// <summary>WeekendInfo EventType: "Race", "Practice", "Qualify", "Test", ... ("" when unknown).</summary>
    public string EventType { get; set; } = "";
    public int LeagueId { get; set; }
    public bool IsTeamRacing { get; set; }
    /// <summary>0 = unlimited / unknown.</summary>
    public int IncidentLimit { get; set; }
    public int DriverCarIdx { get; set; } = -1;
    /// <summary>0 = unknown.</summary>
    public float DriverCarFuelMaxLtr { get; set; }
    /// <summary>Tank restriction (BoP / series rules), fraction 0..1 of DriverCarFuelMaxLtr.</summary>
    public float DriverCarMaxFuelPct { get; set; } = 1f;
    public float DriverCarSLFirstRpm { get; set; } = 6500f;
    public float DriverCarSLShiftRpm { get; set; } = 7800f;
    public float DriverCarSLBlinkRpm { get; set; } = 8200f;
    /// <summary>0 = unknown.</summary>
    public float DriverCarEstLapTime { get; set; }

    // Race Control keys (docs/race-control/01 §3.1, SDK-11, SDK-12, SDK-20). Null = the key is absent or unreadable;
    // a present string key with an empty value is "" (AltAssetTag is empty for the default service rules).

    /// <summary>WeekendInfo AltAssetTag ("", IMSA, NEC, DTM …); null when absent.</summary>
    public string? AltAssetTag { get; set; }
    /// <summary>WeekendInfo DCRuleSet; null when absent.</summary>
    public string? DCRuleSet { get; set; }
    /// <summary>WeekendInfo MinDrivers; null when absent.</summary>
    public int? MinDrivers { get; set; }
    /// <summary>WeekendInfo MaxDrivers; null when absent.</summary>
    public int? MaxDrivers { get; set; }
    /// <summary>WeekendInfo NumCarClasses; null when absent.</summary>
    public int? NumCarClasses { get; set; }
    /// <summary>DriverInfo DriverCarFuelKgPerLtr, kg/L (FuelUsePerHour kg/h → L/h); null when absent.</summary>
    public float? DriverCarFuelKgPerLtr { get; set; }

    public Dictionary<int, string> SessionTypesByNum { get; } = new();
    /// <summary>SessionLaps per session number (0 = unlimited / not lap-limited).</summary>
    public Dictionary<int, int> SessionLapsByNum { get; } = new();
    /// <summary>SessionTime per session number, seconds (0 = unlimited).</summary>
    public Dictionary<int, double> SessionTimeSecByNum { get; } = new();
    public Dictionary<int, Dictionary<int, YamlSessionResult>> SessionResultsByNum { get; } = new();
    public Dictionary<int, YamlDriverMeta> DriversByIdx { get; } = new();
    /// <summary>Race starting grid: CarIdx -> 1-based class position from QualifyResultsInfo.</summary>
    public Dictionary<int, int> GridClassPosByIdx { get; } = new();
}

/// <summary>
/// Fast, zero-dependency parser tailored for iRacing SessionInfo YAML.
/// </summary>
public static class IRacingYamlParser
{
    /// <summary>
    /// Plausibility check of a SessionInfo document after parsing. Null = usable. iRacing writes a complete YAML
    /// document ("---" … "...") that always has WeekendInfo and DriverInfo; a document that starts but does not
    /// end is truncated (torn read, damaged recording) and must not replace good metadata.
    /// </summary>
    public static string? Validate(string yaml, YamlSessionMeta meta)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return "empty document";
        if (yaml.IndexOf("WeekendInfo:", StringComparison.Ordinal) < 0) return "no WeekendInfo section";
        if (yaml.IndexOf("DriverInfo:", StringComparison.Ordinal) < 0) return "no DriverInfo section";
        string head = yaml.TrimStart();
        if (head.StartsWith("---", StringComparison.Ordinal))
        {
            string tail = yaml.TrimEnd('\0', '\r', '\n', ' ');
            if (!tail.EndsWith("\n...", StringComparison.Ordinal) && !tail.EndsWith("\r\n...", StringComparison.Ordinal))
                return "document is truncated (no end marker)";
        }
        if (meta.DriverCarIdx < 0) return "DriverInfo has no DriverCarIdx";
        return null;
    }

    public static YamlSessionMeta Parse(string yaml)
    {
        var meta = new YamlSessionMeta();
        if (string.IsNullOrWhiteSpace(yaml)) return meta;

        string section = "";
        bool inDriversList = false;
        bool inSessionsList = false;
        bool inResultsPositions = false;
        YamlDriverMeta? currentDriver = null;
        YamlSessionResult? currentResult = null;
        int currentSessionNum = -1;
        int gridCarIdx = -1, gridClassPos = -1;

        void FlushGrid()
        {
            if (gridCarIdx >= 0 && gridClassPos >= 0)
                meta.GridClassPosByIdx[gridCarIdx] = gridClassPos + 1; // YAML is 0-based
            gridCarIdx = -1;
            gridClassPos = -1;
        }

        var lines = yaml.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i].TrimEnd('\r');
            if (raw.Length == 0 || raw[0] == '#' || raw == "---" || raw == "...") continue;

            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ') indent++;
            string trimmed = raw.Substring(indent);

            if (indent == 0 && trimmed.EndsWith(':'))
            {
                FlushDriver(meta, ref currentDriver);
                FlushResult(meta, currentSessionNum, ref currentResult);
                FlushGrid();
                section = trimmed.TrimEnd(':');
                inDriversList = false;
                inSessionsList = false;
                inResultsPositions = false;
                continue;
            }

            if (section == "QualifyResultsInfo")
            {
                // QualifyResultsInfo:
                //  Results:
                //  - Position: 0
                //    ClassPosition: 0
                //    CarIdx: 12
                bool isNew = trimmed.StartsWith("- ");
                if (isNew) FlushGrid();
                string gLine = isNew ? trimmed.Substring(2).Trim() : trimmed;
                if (TrySplitKv(gLine, out string gk, out string gv))
                {
                    if (gk == "CarIdx" && int.TryParse(gv, out int gi)) gridCarIdx = gi;
                    else if (gk == "ClassPosition" && int.TryParse(gv, out int gc)) gridClassPos = gc;
                }
                continue;
            }

            if (section == "WeekendInfo")
            {
                if (TrySplitKv(trimmed, out string k, out string v))
                {
                    switch (k)
                    {
                        case "TrackDisplayName":
                            meta.TrackDisplayName = Unquote(v);
                            break;
                        case "TrackLength":
                            meta.TrackLengthMeters = ParseTrackLengthMeters(v);
                            break;
                        case "TrackID":
                            if (int.TryParse(v, out int tid)) meta.TrackId = tid;
                            break;
                        case "TrackConfigName":
                            meta.TrackConfigName = Unquote(v);
                            break;
                        case "SessionID":
                            if (int.TryParse(v, out int sid)) meta.SessionId = sid;
                            break;
                        case "SubSessionID":
                            if (int.TryParse(v, out int ssid)) meta.SubSessionId = ssid;
                            break;
                        case "TeamRacing":
                            meta.IsTeamRacing = v.Trim() == "1";
                            break;
                        case "Official":
                            meta.IsOfficial = v.Trim() == "1";
                            break;
                        case "EventType":
                            meta.EventType = Unquote(v).Trim();
                            break;
                        case "LeagueID":
                            if (int.TryParse(v, out int league)) meta.LeagueId = league;
                            break;
                        case "IncidentLimit":
                            if (int.TryParse(v, out int lim) && lim > 0) meta.IncidentLimit = lim;
                            else if (v.Contains("unlimited", StringComparison.OrdinalIgnoreCase)) meta.IncidentLimit = 0;
                            break;
                        case "AltAssetTag":
                            meta.AltAssetTag = Unquote(v);
                            break;
                        case "DCRuleSet":
                            meta.DCRuleSet = Unquote(v);
                            break;
                        case "MinDrivers":
                            meta.MinDrivers = ParseNullableInt(v);
                            break;
                        case "MaxDrivers":
                            meta.MaxDrivers = ParseNullableInt(v);
                            break;
                        case "NumCarClasses":
                            meta.NumCarClasses = ParseNullableInt(v);
                            break;
                    }
                }
            }
            else if (section == "SessionInfo")
            {
                if (trimmed == "Sessions:")
                {
                    inSessionsList = true;
                    inResultsPositions = false;
                    continue;
                }
                if (!inSessionsList) continue;

                // New session entry at indent <= 2 (" - SessionNum: 0")
                if (indent <= 2 && trimmed.StartsWith("- "))
                {
                    FlushResult(meta, currentSessionNum, ref currentResult);
                    inResultsPositions = false;
                    string sKv = trimmed.Substring(2).Trim();
                    if (TrySplitKv(sKv, out string sk, out string sv) && sk == "SessionNum" && int.TryParse(sv, out int sNum))
                        currentSessionNum = sNum;
                    continue;
                }

                if (trimmed == "ResultsPositions:")
                {
                    inResultsPositions = true;
                    continue;
                }

                if (inResultsPositions)
                {
                    // Exited ResultsPositions list back to session-level key (indent <= 4 and not "- ")
                    if (indent <= 4 && !trimmed.StartsWith("- "))
                    {
                        FlushResult(meta, currentSessionNum, ref currentResult);
                        inResultsPositions = false;
                    }
                    else
                    {
                        bool isNewRes = trimmed.StartsWith("- ");
                        string rLine = isNewRes ? trimmed.Substring(2).Trim() : trimmed;
                        if (isNewRes)
                        {
                            FlushResult(meta, currentSessionNum, ref currentResult);
                            currentResult = new YamlSessionResult();
                        }
                        if (currentResult != null && TrySplitKv(rLine, out string rk, out string rv))
                        {
                            switch (rk)
                            {
                                case "Position":
                                    if (int.TryParse(rv, out int rPos)) currentResult.Position = rPos;
                                    break;
                                case "ClassPosition":
                                    if (int.TryParse(rv, out int rCPos)) currentResult.ClassPosition = rCPos;
                                    break;
                                case "CarIdx":
                                    if (int.TryParse(rv, out int rIdx)) currentResult.CarIdx = rIdx;
                                    break;
                                case "FastestTime":
                                    if (TryParseFloat(rv, out float ft) && ft > 0f) currentResult.FastestTime = ft;
                                    break;
                                case "LastTime":
                                    if (TryParseFloat(rv, out float lt) && lt > 0f) currentResult.LastTime = lt;
                                    break;
                                case "LapsComplete":
                                    if (int.TryParse(rv, out int lc) && lc >= 0) currentResult.LapsComplete = lc;
                                    break;
                                case "Lap":
                                    currentResult.Lap = ParseNullableInt(rv);
                                    break;
                                case "Time":
                                    currentResult.Time = ParseNullableFloat(rv);
                                    break;
                                case "FastestLap":
                                    currentResult.FastestLap = ParseNullableInt(rv);
                                    break;
                                case "LapsDriven":
                                    currentResult.LapsDriven = ParseNullableFloat(rv);
                                    break;
                                case "ReasonOutId":
                                    currentResult.ReasonOutId = ParseNullableInt(rv);
                                    break;
                            }
                        }
                        continue;
                    }
                }

                string kvLine = trimmed.StartsWith("- ") ? trimmed.Substring(2).Trim() : trimmed;
                if (TrySplitKv(kvLine, out string k, out string v))
                {
                    if (k == "SessionNum" && int.TryParse(v, out int sNum))
                        currentSessionNum = sNum;
                    else if (k == "SessionType" && currentSessionNum >= 0)
                        meta.SessionTypesByNum[currentSessionNum] = Unquote(v).ToUpperInvariant();
                    else if (k == "SessionLaps" && currentSessionNum >= 0)
                        meta.SessionLapsByNum[currentSessionNum] = int.TryParse(Unquote(v), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sl) && sl is > 0 and < 30000 ? sl : 0;
                    else if (k == "SessionTime" && currentSessionNum >= 0)
                    {
                        string tv = Unquote(v);
                        int sp = tv.IndexOf(' ');
                        meta.SessionTimeSecByNum[currentSessionNum] = TryParseFloat(sp > 0 ? tv[..sp] : tv, out float sec) && sec is > 0f and < 600000f ? sec : 0.0;
                    }
                }
            }
            else if (section == "DriverInfo")
            {
                if (trimmed == "Drivers:")
                {
                    inDriversList = true;
                    continue;
                }

                if (!inDriversList)
                {
                    if (TrySplitKv(trimmed, out string k, out string v))
                    {
                        switch (k)
                        {
                            case "DriverCarIdx":
                                if (int.TryParse(v, out int idx)) meta.DriverCarIdx = idx;
                                break;
                            case "DriverCarFuelMaxLtr":
                                if (TryParseFloat(v, out float maxF) && maxF > 1f) meta.DriverCarFuelMaxLtr = maxF;
                                break;
                            case "DriverCarMaxFuelPct":
                                if (TryParseFloat(v, out float maxPct) && maxPct > 0f)
                                    meta.DriverCarMaxFuelPct = maxPct > 1.0001f ? Math.Clamp(maxPct / 100f, 0.05f, 1f) : Math.Max(0.05f, maxPct);
                                break;
                            case "DriverCarSLFirstRPM":
                                if (TryParseFloat(v, out float sl1) && sl1 > 500f) meta.DriverCarSLFirstRpm = sl1;
                                break;
                            case "DriverCarSLShiftRPM":
                                if (TryParseFloat(v, out float sl2) && sl2 > 500f) meta.DriverCarSLShiftRpm = sl2;
                                break;
                            case "DriverCarSLBlinkRPM":
                                if (TryParseFloat(v, out float sl3) && sl3 > 500f) meta.DriverCarSLBlinkRpm = sl3;
                                break;
                            case "DriverCarEstLapTime":
                                if (TryParseFloat(v, out float lapT) && lapT > 10f) meta.DriverCarEstLapTime = lapT;
                                break;
                            case "DriverCarFuelKgPerLtr":
                                meta.DriverCarFuelKgPerLtr = ParseNullableFloat(v);
                                break;
                        }
                    }
                    continue;
                }

                bool isNewDriver = trimmed.StartsWith("- ");
                string line = isNewDriver ? trimmed.Substring(2).Trim() : trimmed;
                if (isNewDriver)
                {
                    FlushDriver(meta, ref currentDriver);
                    currentDriver = new YamlDriverMeta();
                }

                if (currentDriver == null) continue;
                if (TrySplitKv(line, out string dk, out string dv))
                {
                    switch (dk)
                    {
                        case "CarIdx":
                            if (int.TryParse(dv, out int cIdx)) currentDriver.CarIdx = cIdx;
                            break;
                        case "UserName":
                            currentDriver.UserName = Unquote(dv);
                            break;
                        case "AbbrevName":
                            currentDriver.AbbrevName = Unquote(dv);
                            break;
                        case "CarNumber":
                            currentDriver.CarNumber = Unquote(dv);
                            break;
                        case "CarScreenName":
                        case "CarScreenNameShort":
                            if (string.IsNullOrEmpty(currentDriver.CarScreenName))
                                currentDriver.CarScreenName = Unquote(dv);
                            break;
                        case "CarPath":
                            currentDriver.CarPath = Unquote(dv);
                            break;
                        case "CarIsPaceCar":
                            if (int.TryParse(dv, out int pc)) currentDriver.CarIsPaceCar = pc;
                            break;
                        case "IsSpectator":
                            if (int.TryParse(dv, out int sp)) currentDriver.IsSpectator = sp;
                            break;
                        case "CarClassID":
                            if (int.TryParse(dv, out int cid)) currentDriver.CarClassId = cid;
                            break;
                        case "CarClassShortName":
                            string sn = Unquote(dv);
                            if (!string.IsNullOrWhiteSpace(sn)) currentDriver.CarClassShortName = sn;
                            break;
                        case "CarClassColor":
                            currentDriver.CarClassColorHex = ParseHexColor(dv, "#F5A623");
                            break;
                        case "CarClassEstLapTime":
                            if (TryParseFloat(dv, out float est) && est > 10f) currentDriver.CarClassEstLapTime = est;
                            break;
                        case "TeamName":
                            currentDriver.TeamName = Unquote(dv);
                            break;
                        case "UserID":
                            if (int.TryParse(dv, out int uid)) currentDriver.UserId = uid;
                            break;
                        case "TeamID":
                            if (int.TryParse(dv, out int teamId)) currentDriver.TeamId = teamId;
                            break;
                        case "CarIsAI":
                            currentDriver.IsAi = dv.Trim() == "1";
                            break;
                        case "IRating":
                            if (int.TryParse(dv, out int ir) && ir > 0) currentDriver.IRating = ir;
                            break;
                        case "LicString":
                            currentDriver.LicString = FormatLicense(Unquote(dv));
                            break;
                        case "LicColor":
                            currentDriver.LicColorHex = ParseHexColor(dv, "#3B82F6");
                            break;
                    }
                }
            }
        }

        FlushDriver(meta, ref currentDriver);
        FlushResult(meta, currentSessionNum, ref currentResult);
        FlushGrid();
        return meta;
    }

    private static void FlushResult(YamlSessionMeta meta, int sessionNum, ref YamlSessionResult? res)
    {
        if (res != null && sessionNum >= 0 && res.CarIdx >= 0)
        {
            if (!meta.SessionResultsByNum.TryGetValue(sessionNum, out var dict))
            {
                dict = new Dictionary<int, YamlSessionResult>();
                meta.SessionResultsByNum[sessionNum] = dict;
            }
            dict[res.CarIdx] = res;
        }
        res = null;
    }

    private static void FlushDriver(YamlSessionMeta meta, ref YamlDriverMeta? driver)
    {
        if (driver != null && driver.CarIdx >= 0)
        {
            if (string.IsNullOrWhiteSpace(driver.AbbrevName))
                driver.AbbrevName = AbbreviateName(driver.UserName);
            driver.Brand = CarBrandResolver.Resolve(driver.CarScreenName, driver.CarPath);
            meta.DriversByIdx[driver.CarIdx] = driver;
        }
        driver = null;
    }

    private static bool TrySplitKv(string line, out string key, out string val)
    {
        int idx = line.IndexOf(':');
        if (idx <= 0)
        {
            key = "";
            val = "";
            return false;
        }
        key = line.Substring(0, idx).Trim();
        val = line.Substring(idx + 1).Trim();
        return true;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s.Substring(1, s.Length - 2);
        return s;
    }

    private static bool TryParseFloat(string s, out float result)
    {
        var tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) { result = 0f; return false; }
        string token = tokens[0];
        return float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    /// <summary>Integer value of a Race Control key (01 §3.1); null when it does not parse.</summary>
    private static int? ParseNullableInt(string s)
        => int.TryParse(Unquote(s).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

    /// <summary>Number of a Race Control key (01 §3.1), first token, units ignored; null when it does not parse.</summary>
    private static float? ParseNullableFloat(string s)
        => TryParseFloat(Unquote(s), out float v) && float.IsFinite(v) ? v : null;

    private static float ParseTrackLengthMeters(string s)
    {
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return 0f;
        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
            return 0f;
        if (parts.Length > 1 && parts[1].StartsWith("mi", StringComparison.OrdinalIgnoreCase))
            return val * 1609.344f;
        return val * 1000f;
    }

    private static string ParseHexColor(string raw, string fallback)
    {
        string clean = Unquote(raw).Trim();
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean.Substring(2);
        if (clean.StartsWith("#"))
            clean = clean.Substring(1);
        if (clean.Length == 6)
        {
            // Avoid invisible black/dark default class colors (0x000000 / 0xffffff)
            if (clean.Equals("000000", StringComparison.OrdinalIgnoreCase)) return fallback;
            return "#" + clean.ToUpperInvariant();
        }
        return fallback;
    }

    private static string FormatLicense(string lic)
    {
        // e.g. "A 4.99" -> "A 4.9"
        var parts = lic.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float sr))
            return string.Create(CultureInfo.InvariantCulture, $"{parts[0]} {Math.Floor(sr * 100f + 0.5f) / 100f:0.00}"); // never culture-dependent, never rounds 4.99 up
        return lic.Trim();
    }

    public static string AbbreviateName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "Driver";
        var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0];
        return $"{parts[0][0]}. {parts[^1]}";
    }
}
