// 核心：讀 Power.log，記住每位對手上次的陣容。這個檔案不碰畫面。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BoardPeek
{
    public class Entity
    {
        public int Id;
        public string CardId = "";
        public Dictionary<string, string> Tags = new Dictionary<string, string>();
        public int Int(params string[] keys)
        {
            foreach (var k in keys)
            {
                string s; int v;
                if (Tags.TryGetValue(k, out s) && int.TryParse(s, out v)) return v;
            }
            return 0;
        }
        public string Str(string k) { string s; return Tags.TryGetValue(k, out s) ? s : ""; }
    }

    public class Minion
    {
        public string CardId;
        public int Atk, Health, Pos;
        public bool Golden, Taunt, Shield, Poison, Venom, Reborn, Windfury, Stealth;
    }

    // 某位對手在某一回合開打前的陣容
    public class Snapshot
    {
        public int PlayerId, Round;
        public string HeroCardId;
        public List<Minion> Minions = new List<Minion>();
    }

    public class HeroRow
    {
        public int PlayerId, Place, Team;
        public string CardId;
        public bool Me;
    }

    // 雙人模式：每回合兩個人各自打得如何
    public class DuoRound { public int Round; public double Mine = -1, Mate = -1; }
    public class DuoSummary
    {
        public string MyCard, MateCard; public int Place;
        public List<DuoRound> Rounds = new List<DuoRound>();
        static double Avg(IEnumerable<double> v) { var a = v.Where(x => x >= 0).ToList(); return a.Count == 0 ? 0 : a.Average(); }
        public double MyAvg { get { return Avg(Rounds.Select(r => r.Mine)); } }
        public double MateAvg { get { return Avg(Rounds.Select(r => r.Mate)); } }
        // -1 = 你比較拖，1 = 隊友比較拖，0 = 差不多，null = 回合太少
        public int? Verdict
        {
            get
            {
                if (Rounds.Count(r => r.Mine >= 0) < 4 || Rounds.Count(r => r.Mate >= 0) < 4) return null;
                double d = MyAvg - MateAvg;
                return Math.Abs(d) < 0.15 ? 0 : d < 0 ? -1 : 1;
            }
        }
    }

    // 算法：每段戰鬥看「誰在場」打掉對手多少場面，再加上自己最後剩多少。
    // 剛好換掉一整隊、自己也倒了 = 1.0
    class DuoMeter
    {
        readonly Func<int, double> board; readonly int me, foe;
        string f, e; bool armed, open; double f0, e0, f1, e1; bool seen;
        readonly Dictionary<string, double> full = new Dictionary<string, double>();
        readonly Dictionary<string, double[]> now = new Dictionary<string, double[]>();
        public readonly Dictionary<int, Dictionary<int, double>> Scores = new Dictionary<int, Dictionary<int, double>>(); // 回合 -> 玩家 -> 分數
        public DuoMeter(int mePid, int foePid, Func<int, double> value) { me = mePid; foe = foePid; board = value; }

        public void StartRound() { f = me.ToString(); e = null; armed = open = seen = false; full.Clear(); now.Clear(); }
        public void Swap(bool friend, string who)
        {
            if (friend && who == f) return;
            Close(board(me), board(foe));
            if (friend) f = who; else e = who;
            armed = true;
        }
        public void TopBlock() // 換人那段資料結束、下一段開始：這時雙方場面才完整
        {
            if (!armed || f == null || e == null) return;
            armed = false; open = true; seen = false; f0 = board(me); e0 = board(foe);
            if (!full.ContainsKey("f" + f)) full["f" + f] = Math.Max(1, f0);
            if (!full.ContainsKey("e" + e)) full["e" + e] = Math.Max(1, e0);
        }
        public void After() { if (open) { f1 = board(me); e1 = board(foe); seen = true; } }
        void Close(double fLeft, double eLeft)
        {
            if (!open) return;
            open = false;
            double[] v; if (!now.TryGetValue(f, out v)) now[f] = v = new double[2];
            v[0] += Clamp((e0 - eLeft) / full["e" + e]); v[1] = Clamp(fLeft / full["f" + f]);
        }
        static double Clamp(double x) { return Math.Max(0, Math.Min(1, x)); }
        public void EndRound(int round)
        {
            if (seen) Close(f1, e1); else open = false; // 用清場之前的場面，不把清場算成打倒
            if (now.Count > 0)
            {
                var r = new Dictionary<int, double>(); int pid;
                foreach (var kv in now) if (int.TryParse(kv.Key, out pid)) r[pid] = kv.Value[0] + kv.Value[1];
                Scores[round] = r;
            }
            now.Clear(); full.Clear(); armed = false; e = null;
        }
    }

    public class LogParser
    {
        readonly HashSet<int> inPlay = new HashSet<int>();
        DuoMeter meter, oldMeter; bool sawShown, shownDone, doneNow;
        public DuoSummary LastDuo; public int DuoGames; // 每打完一場雙人就加一
        Dictionary<int, Entity> ents = new Dictionary<int, Entity>();
        Dictionary<int, int> shownPlace = new Dictionary<int, int>(); // 跟著動畫走的名次
        Dictionary<string, string> names = new Dictionary<string, string>();
        Dictionary<int, Snapshot> snaps = new Dictionary<int, Snapshot>();
        Dictionary<int, Snapshot> oldSnaps = new Dictionary<int, Snapshot>();
        string oldSeed = "", seed = "";
        Entity cur, curShown, game, mePlayer, pendingHero;
        int me = -1, dummy = -1, nextOpp = -1;
        Entity dummyPlayer; int pendingPid;

        public int Turn;
        public bool InBattlegrounds, Duos, Truncated;
        public bool Finished { get { return sawShown ? shownDone : doneNow; } } // 以畫面播到哪裡為準，不提早爆雷
        public event Action<Snapshot> Recorded;

        public int Round { get { return (Turn + 1) / 2; } }
        public Snapshot Get(int playerId) { Snapshot s; return snaps.TryGetValue(playerId, out s) ? s : null; }
        public string NameOf(string cardId)
        {
            string s;
            return cardId != null && names.TryGetValue(cardId, out s) ? s : "";
        }

        public void Line(string line)
        {
            if (line.Length < 20) return;
            if (line.IndexOf("Truncating log", StringComparison.Ordinal) >= 0) { Truncated = true; return; }
            int g = line.IndexOf("GameState.DebugPrint", StringComparison.Ordinal);
            if (g >= 0 && g < 24)
            {
                int p = line.IndexOf("DebugPrintPower() - ", g, StringComparison.Ordinal);
                if (p >= 0) { Power(line.Substring(p + 20)); return; }
                if (line.IndexOf("DebugPrintGame() - GameType=", g, StringComparison.Ordinal) >= 0)
                {
                    string t = line.Substring(line.IndexOf("GameType=", StringComparison.Ordinal) + 9).Trim();
                    InBattlegrounds = t.StartsWith("GT_BATTLEGROUNDS", StringComparison.Ordinal);
                    if (InBattlegrounds && t.IndexOf("DUO", StringComparison.Ordinal) >= 0) Duos = true;
                }
                return;
            }
            int l = line.IndexOf("PowerTaskList.DebugPrintPower() - ", StringComparison.Ordinal);
            if (l >= 0 && l < 24) Shown(line.Substring(l + 34));
        }

        // ---- GameState：伺服器剛送來的資料，用來記陣容 ----
        void Power(string raw)
        {
            string s = raw.TrimStart(' ');
            bool top = s.Length == raw.Length;
            s = s.TrimEnd();

            if (pendingHero != null && top && (s.StartsWith("BLOCK_") || s.StartsWith("SUB_SPELL_END") || s.IndexOf(" tag=STEP ") >= 0))
                Commit();

            // 英雄出手 = 這回合分出勝負，之後遊戲會還原場面，所以在這裡結算
            if (meter != null && Turn % 2 == 0 && (s.StartsWith("BLOCK_START BlockType=ATTACK Entity=[") || s.StartsWith("BLOCK_START BlockType=1 Entity=[")))
            {
                int z = s.IndexOf("] EffectCardId", StringComparison.Ordinal);
                Entity a = z > 0 ? Find(s.Substring(s.IndexOf('['), z - s.IndexOf('[') + 1)) : null;
                if (a != null && a.Str("CARDTYPE") == "HERO") meter.EndRound(Turn / 2);
            }
            if (meter != null && top && Turn % 2 == 0)
            {
                if (s.StartsWith("BLOCK_START")) meter.TopBlock();
                else if (s.StartsWith("BLOCK_END") || s.StartsWith("SUB_SPELL_END")) meter.After();
            }

            if (s.StartsWith("tag="))
            {
                string k, v;
                if (cur != null && SplitTag(s, out k, out v)) SetTag(cur, k, v);
                return;
            }
            if (s.StartsWith("TAG_CHANGE Entity=") || s.StartsWith("HIDE_ENTITY - Entity="))
            {
                cur = null;
                int t = s.LastIndexOf(" tag=", StringComparison.Ordinal);
                if (t < 0) return;
                string k, v;
                if (!SplitTag(s.Substring(t + 1), out k, out v)) return;
                int eq = s.IndexOf("Entity=", StringComparison.Ordinal) + 7;
                string who = s.Substring(eq, t - eq);
                if (k == "HERO_ENTITY") { HeroChanged(v); return; }
                if (who == "GameEntity") { if (game != null) SetTag(game, k, v); return; }
                Entity e = Find(who);
                if (e != null) SetTag(e, k, v);
                else if (k == "NEXT_OPPONENT_PLAYER_ID") int.TryParse(v, out nextOpp);
                return;
            }
            if (s.StartsWith("FULL_ENTITY - Creating ID="))
            {
                int sp = s.IndexOf(' ', 26), id;
                if (sp > 0 && int.TryParse(s.Substring(26, sp - 26), out id)) { cur = Ent(id); cur.Tags.Clear(); inPlay.Remove(id); cur.CardId = After(s, "CardID="); }
                return;
            }
            if (s.StartsWith("SHOW_ENTITY - Updating Entity=") || s.StartsWith("CHANGE_ENTITY - Updating Entity="))
            {
                int eq = s.IndexOf("Entity=", StringComparison.Ordinal) + 7, c = s.LastIndexOf(" CardID=", StringComparison.Ordinal);
                cur = c > eq ? Find(s.Substring(eq, c - eq)) : null;
                if (cur != null) cur.CardId = s.Substring(c + 8).Trim();
                return;
            }
            if (s.StartsWith("Player EntityID="))
            {
                int id = Num(s, "EntityID="), pid = Num(s, "PlayerID=");
                cur = Ent(id);
                if (s.IndexOf("[hi=0 ", StringComparison.Ordinal) >= 0) { dummy = pid; dummyPlayer = cur; } else { me = pid; mePlayer = cur; }
                return;
            }
            if (s.StartsWith("GameEntity EntityID=")) { cur = game = Ent(Num(s, "EntityID=")); return; }
            if (s.StartsWith("CREATE_GAME")) { Reset(); return; }
            cur = null;
        }

        void SetTag(Entity e, string k, string v)
        {
            e.Tags[k] = v;
            if (k == "ZONE") { if (v == "PLAY") inPlay.Add(e.Id); else inPlay.Remove(e.Id); }
            if (e == mePlayer && v != "0" && (k == "BACON_DUO_TEAMMATE_PLAYER_ID" || k == "2939")) Duos = InBattlegrounds = true;
            if (e == game)
            {
                if (k == "TURN")
                {
                    int.TryParse(v, out Turn);
                    if (Duos && meter == null && me > 0 && dummy > 0) meter = new DuoMeter(me, dummy, BoardValue);
                    if (meter != null && Turn % 2 == 0) meter.StartRound();
                }
                else if ((k == "STATE" && v == "COMPLETE") || (k == "STEP" && v == "FINAL_GAMEOVER")) { doneNow = true; if (meter != null) meter.EndRound(Turn / 2); }
                else if (k == "GAME_SEED" || k == "2042")
                {
                    seed = v;
                    if (v == oldSeed && v != "0") { snaps = oldSnaps; meter = oldMeter; } // 同一場斷線重連，保留先前記錄
                }
            }
        }

        void Reset()
        {
            oldSnaps = snaps; oldSeed = seed; seed = "";
            snaps = new Dictionary<int, Snapshot>();
            ents.Clear(); shownPlace.Clear();
            cur = curShown = game = mePlayer = pendingHero = null;
            me = dummy = nextOpp = -1; dummyPlayer = null; Turn = 0; doneNow = shownDone = sawShown = false; oldMeter = meter; meter = null; inPlay.Clear(); InBattlegrounds = Duos = false;
        }

        // 對面換上一位真正的對手（帶有 PLAYER_ID）時，準備拍下陣容
        void HeroChanged(string v)
        {
            int id; Entity h;
            if (!int.TryParse(v, out id) || !ents.TryGetValue(id, out h)) return;
            if (meter != null && Turn % 2 == 0) Meter(h);
            if (h.Int("CONTROLLER") != dummy) return;
            Commit();
            pendingPid = WhoIs(h);
            pendingHero = pendingPid > 0 ? h : null;
        }

        void Meter(Entity h)
        {
            int pid = h.Int("PLAYER_ID"), c = h.Int("CONTROLLER");
            if (c == me) { if (pid > 0) meter.Swap(true, pid.ToString()); }
            else if (c == dummy)
            {
                bool ghost = h.CardId.IndexOf("KelThuzad") >= 0 || h.CardId.IndexOf("Deathwhisper") >= 0;
                if (pid > 0 && pid != dummy) meter.Swap(false, pid.ToString());
                else if (ghost) meter.Swap(false, h.CardId);
                else meter.EndRound(Turn / 2);
            }
        }
        double BoardValue(int controller)
        {
            double sum = 0;
            foreach (int id in inPlay)
            {
                Entity e; if (!ents.TryGetValue(id, out e)) continue;
                if (e.Str("CARDTYPE") == "MINION" && e.Int("CONTROLLER") == controller) sum += e.Int("ATK") + Math.Max(0, e.Int("HEALTH") - e.Int("DAMAGE"));
            }
            return sum;
        }
        void FinishDuo()
        {
            if (!Duos || meter == null) return;
            var team = Leaderboard().FirstOrDefault(x => x.Any(r => r.Me));
            var mate = team == null ? null : team.FirstOrDefault(r => !r.Me);
            if (mate == null || meter.Scores.Count == 0) return;
            var d = new DuoSummary { MyCard = team.First(r => r.Me).CardId, MateCard = mate.CardId, Place = (int)Math.Round(team.Average(r => r.Place)) };
            foreach (var kv in meter.Scores.OrderBy(x => x.Key))
            {
                double a, b; var row = new DuoRound { Round = kv.Key };
                if (kv.Value.TryGetValue(me, out a)) row.Mine = a;
                if (kv.Value.TryGetValue(mate.PlayerId, out b)) row.Mate = b;
                d.Rounds.Add(row);
            }
            LastDuo = d; DuoGames++;
        }

        // 這個戰鬥英雄是左側的哪一位？-1 = 酒保或已淘汰玩家的替身，不記
        int WhoIs(Entity h)
        {
            if (Turn % 2 != 0) return -1; // 奇數是購物，偶數才是戰鬥
            if (dummyPlayer != null && h.Id == dummyPlayer.Int("HERO_ENTITY")) return -1;
            if (h.CardId.IndexOf("BaconShopBob") >= 0 || h.CardId.IndexOf("KelThuzad") >= 0 || h.CardId.IndexOf("Deathwhisper") >= 0) return -1;
            int pid = h.Int("PLAYER_ID");
            if (pid > 0) return pid == dummy ? -1 : pid;
            var same = Leaderboard().SelectMany(x => x).Where(r => r.CardId == h.CardId && !r.Me).ToList();
            return same.Count == 1 ? same[0].PlayerId : (Duos ? -1 : nextOpp);
        }

        void Commit()
        {
            Entity h = pendingHero;
            pendingHero = null;
            if (h == null) return;
            int pid = pendingPid;
            Snapshot prev = Get(pid);
            if (prev != null && prev.Round == Turn / 2) return; // 同一回合只記開打前那一次
            var s = new Snapshot { PlayerId = pid, Round = Turn / 2, HeroCardId = h.CardId };
            foreach (Entity e in ents.Values)
            {
                if (e.Str("CARDTYPE") != "MINION" || e.Str("ZONE") != "PLAY" || e.Int("CONTROLLER") != dummy) continue;
                s.Minions.Add(new Minion
                {
                    CardId = e.CardId, Atk = e.Int("ATK"), Health = e.Int("HEALTH") - e.Int("DAMAGE"), Pos = e.Int("ZONE_POSITION"),
                    Golden = e.Int("PREMIUM") > 0, Taunt = e.Int("TAUNT") > 0, Shield = e.Int("DIVINE_SHIELD") > 0,
                    Poison = e.Int("POISONOUS") > 0, Venom = e.Int("VENOMOUS", "2853") > 0, Reborn = e.Int("REBORN", "1085") > 0,
                    Windfury = e.Int("WINDFURY") > 0, Stealth = e.Int("STEALTH") > 0
                });
            }
            s.Minions = s.Minions.OrderBy(m => m.Pos).ToList();
            snaps[pid] = s;
            if (Recorded != null) Recorded(s);
        }

        // ---- PowerTaskList：畫面正在播放的進度，用來對齊左側名次，並收集卡名 ----
        void Shown(string raw)
        {
            string s = raw.Trim();
            Learn(s);
            sawShown = true;
            if (!shownDone && s.StartsWith("TAG_CHANGE Entity=GameEntity tag=STATE value=COMPLETE")) { shownDone = true; FinishDuo(); }
            if (s.StartsWith("tag="))
            {
                string k, v; int n;
                if (curShown != null && s.StartsWith("tag=PLAYER_LEADERBOARD_PLACE ") && SplitTag(s, out k, out v) && int.TryParse(v, out n)) shownPlace[curShown.Id] = n;
                return;
            }
            curShown = null;
            if (s.StartsWith("FULL_ENTITY") || s.StartsWith("SHOW_ENTITY"))
            {
                int a = s.IndexOf('['), b = s.LastIndexOf(" CardID=", StringComparison.Ordinal);
                if (a > 0 && b > a) curShown = Find(s.Substring(a, b - a));
            }
            else if (s.StartsWith("TAG_CHANGE Entity=") && s.IndexOf(" tag=PLAYER_LEADERBOARD_PLACE ") > 0)
            {
                int t = s.LastIndexOf(" tag=", StringComparison.Ordinal); int n; string k, v;
                Entity e = Find(s.Substring(18, t - 18));
                if (e != null && SplitTag(s.Substring(t + 1), out k, out v) && int.TryParse(v, out n)) shownPlace[e.Id] = n;
            }
        }

        void Learn(string s)
        {
            int a = s.IndexOf("[entityName=", StringComparison.Ordinal);
            if (a < 0) return;
            int b = s.IndexOf(" id=", a, StringComparison.Ordinal), c = s.IndexOf(" cardId=", a, StringComparison.Ordinal);
            if (b < 0 || c < b) return;
            int d = s.IndexOf(' ', c + 8);
            if (d <= c + 8) return;
            string name = s.Substring(a + 12, b - a - 12);
            if (!name.StartsWith("UNKNOWN ENTITY")) names[s.Substring(c + 8, d - c - 8)] = name;
        }

        // 左側名次由上到下。單人一格一位；雙人一格兩位（同隊）
        public List<List<HeroRow>> Leaderboard()
        {
            var byPlayer = new Dictionary<int, HeroRow>();
            foreach (Entity e in ents.Values.OrderBy(x => x.Id))
            {
                int pid = e.Int("PLAYER_ID"), place = e.Int("PLAYER_LEADERBOARD_PLACE"), sp;
                if (pid <= 0 || place <= 0 || e.Str("CARDTYPE") != "HERO") continue;
                if (shownPlace.TryGetValue(e.Id, out sp)) place = sp;
                int team = e.Int("BACON_DUO_TEAM_ID", "3095");
                if (pid == me && team == 0 && mePlayer != null) team = mePlayer.Int("BACON_DUO_TEAM_ID", "3095");
                byPlayer[pid] = new HeroRow { PlayerId = pid, Place = place, Team = team, CardId = e.CardId, Me = pid == me };
            }
            if (!Duos) return byPlayer.Values.OrderBy(r => r.Place).Select(r => new List<HeroRow> { r }).ToList();
            return byPlayer.Values.GroupBy(r => r.Team).OrderBy(x => x.Average(r => r.Place)).Select(x => x.OrderBy(r => r.PlayerId).ToList()).ToList();
        }

        Entity Ent(int id) { Entity e; if (!ents.TryGetValue(id, out e)) ents[id] = e = new Entity { Id = id }; return e; }
        Entity Find(string who)
        {
            who = who.Trim(); int id;
            if (int.TryParse(who, out id)) return Ent(id);
            if (!who.StartsWith("[")) return null;
            int z = who.LastIndexOf(" zone=", StringComparison.Ordinal);
            if (z < 0) return null;
            int a = who.LastIndexOf(" id=", z, StringComparison.Ordinal);
            return a > 0 && int.TryParse(who.Substring(a + 4, z - a - 4), out id) ? Ent(id) : null;
        }
        static bool SplitTag(string s, out string k, out string v)
        {
            k = v = "";
            int i = s.IndexOf(" value=", StringComparison.Ordinal);
            if (i < 4) return false;
            k = s.Substring(4, i - 4); v = s.Substring(i + 7).Trim();
            int sp = v.IndexOf(' '); if (sp > 0) v = v.Substring(0, sp);
            return true;
        }
        static string After(string s, string key) { int i = s.LastIndexOf(key, StringComparison.Ordinal); return i < 0 ? "" : s.Substring(i + key.Length).Trim(); }
        static int Num(string s, string key)
        {
            int i = s.IndexOf(key, StringComparison.Ordinal), n = 0;
            if (i < 0) return -1;
            for (i += key.Length; i < s.Length && char.IsDigit(s[i]); i++) n = n * 10 + (s[i] - '0');
            return n;
        }
    }

    // 一直接著讀檔案新增的部分；遊戲還在寫也能讀
    public class Tail
    {
        readonly string path; long pos; readonly List<byte> rest = new List<byte>();
        public Tail(string p) { path = p; }
        public string Path { get { return path; } }
        public int Read(Action<string> onLine)
        {
            int n = 0;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (f.Length < pos) { pos = 0; rest.Clear(); }
                f.Seek(pos, SeekOrigin.Begin);
                var buf = new byte[1 << 16]; int got;
                while ((got = f.Read(buf, 0, buf.Length)) > 0)
                {
                    pos += got; int start = 0;
                    for (int i = 0; i < got; i++)
                    {
                        if (buf[i] != 10) continue;
                        string line;
                        if (rest.Count > 0)
                        {
                            for (int j = start; j < i; j++) rest.Add(buf[j]);
                            line = Encoding.UTF8.GetString(rest.ToArray()); rest.Clear();
                        }
                        else line = Encoding.UTF8.GetString(buf, start, i - start);
                        start = i + 1; n++;
                        onLine(line.TrimEnd('\r'));
                    }
                    for (int j = start; j < got; j++) rest.Add(buf[j]);
                }
            }
            return n;
        }
    }

    public static class Ini
    {
        // 只補上需要的設定，其他內容原封不動。回傳新內容；不需要改就回傳原文
        public static string Upsert(string text, string section, params string[] pairs)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[lines.Count - 1].Trim() == "") lines.RemoveAt(lines.Count - 1);
            int at = lines.FindIndex(x => x.Trim().Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase));
            bool changed = false;
            if (at < 0) { lines.Add("[" + section + "]"); at = lines.Count - 1; changed = true; }
            foreach (string pair in pairs)
            {
                string key = pair.Substring(0, pair.IndexOf('=')); int end = at + 1, hit = -1;
                for (; end < lines.Count && !lines[end].TrimStart().StartsWith("["); end++)
                    if (lines[end].Split('=')[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) hit = end;
                if (hit < 0) { lines.Insert(at + 1, pair); changed = true; }
                else if (!lines[hit].Replace(" ", "").Trim().Equals(pair, StringComparison.OrdinalIgnoreCase)) { lines[hit] = pair; changed = true; }
            }
            return changed ? string.Join("\r\n", lines.ToArray()) + "\r\n" : text;
        }
    }
}
