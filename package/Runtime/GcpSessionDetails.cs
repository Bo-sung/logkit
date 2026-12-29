using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LogKit
{
    public enum GcpRunEndReason
    {
        Completed = 1, AbandonedToTitle = 2, AbandonedToHub = 3, Cleared = 4,
        ApplicationQuit = 5, Restarted = 6, SceneExit = 7
    }

    /// <summary>
    /// One opt-in session. Record numeric deltas, a configured skill code and in-game X/Z only.
    /// Active time excludes menus. Disabling consent closes even previously returned references.
    /// </summary>
    public sealed class GcpSessionDetails
    {
        public const int RouteIntervalSeconds = 10;
        private const int MaxMinutes = 360;
        private const int MaxPoints = MaxMinutes * 60 / RouteIntervalSeconds;
        private const int MaxPurchases = 512;
        private const int MaxGrowth = 256;
        private const int MaxEnds = 128;
        private const long MaxGold = 10_000_000_000_000L;
        private const int RouteFlag = 1, SkillFlag = 2, GoldFlag = 4, GrowthFlag = 8, EndFlag = 16;

        private readonly object _gate;
        private readonly bool _development;
        private readonly StringBuilder _points = new StringBuilder();
        private readonly StringBuilder _skills = new StringBuilder();
        private readonly StringBuilder _gold = new StringBuilder();
        private readonly StringBuilder _growth = new StringBuilder();
        private readonly StringBuilder _ends = new StringBuilder();
        private readonly double[] _amounts = new double[7];
        private bool _closed, _menuExit, _hasWallet;
        private int _pointCount, _skillCount, _minute, _growthCount, _endCount, _flags;
        private int _lastPoint, _lastPurchase, _lastElapsed, _lastGrowth, _lastEnd;
        private double _balance;

        internal GcpSessionDetails(object gate, bool development)
        {
            _gate = gate;
            _development = development;
        }

        internal bool HasPurchases => _skillCount > 0;

        private static bool Context(int run, int map) => run >= 0 && run <= 65535 && map >= 0 && map <= 255;
        private static bool Position(int n) => n >= -1000000 && n <= 1000000;
        private static bool Size(int level, int heightDm) => level >= 0 && level <= 9999 && heightDm >= 0 && heightDm <= 10000000;
        private static bool Money(double amount) => amount >= 0 && amount <= MaxGold;
        private static long Cents(double value) => (long)Math.Round(value * 100, MidpointRounding.AwayFromZero);

        private bool Reject(int flag)
        {
            if (!_closed) _flags |= flag;
            return false;
        }

        private static void Row(StringBuilder rows, string format, params object[] fields)
        {
            if (rows.Length != 0) rows.Append(',');
            rows.AppendFormat(CultureInfo.InvariantCulture, format, fields);
        }

        /// <summary>Record a distinct ten-second boundary and rounded world coordinates in metres.</summary>
        public bool RoutePoint(int activeSeconds, int run, int map, int x, int z)
        {
            lock (_gate)
            {
                if (_closed || activeSeconds <= _lastPoint || activeSeconds % RouteIntervalSeconds != 0 ||
                    !Context(run, map) || !Position(x) || !Position(z) || _pointCount >= MaxPoints)
                    return Reject(RouteFlag);
                Row(_points, "[{0},{1},{2},{3},{4}]", activeSeconds, run, map, x, z);
                _lastPoint = activeSeconds;
                _pointCount++;
                return true;
            }
        }

        /// <summary>Record one completed purchase with its UTC timestamp, wall and active clocks, and actual debit.</summary>
        public bool Purchase(int activeMs, int elapsedMs, int run, int map, string skillId, int rank,
            long paid, double balance, bool automatic)
        {
            lock (_gate)
            {
                if (_closed) return false;
                if (activeMs < _lastPurchase || elapsedMs < _lastElapsed || !Context(run, map) ||
                    string.IsNullOrEmpty(skillId) || skillId.Length > 48 ||
                    !Regex.IsMatch(skillId, @"\A[a-z][a-z0-9_]{0,47}\z", RegexOptions.CultureInvariant) ||
                    rank < 0 || rank > 9999 || paid < 0 || paid > MaxGold || !Money(balance))
                    return Reject(SkillFlag);
                // Include a valid debit even if the individual purchase list has reached its cap.
                Wallet(activeMs / 1000, 5, paid, balance);
                if (_skillCount >= MaxPurchases) return Reject(SkillFlag);
                Row(_skills, "[{0},{1},{2},{3},{4},\"{5}\",{6},{7},{8},{9}]",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), elapsedMs, activeMs, run, map, skillId,
                    rank, paid, Cents(balance), automatic ? 1 : 0);
                _lastPurchase = activeMs;
                _lastElapsed = elapsedMs;
                _skillCount++;
                return true;
            }
        }

        /// <summary>Keep only per-minute totals. Sources 0..4 are earnings, 5 is skill debit, 6 is other spending.</summary>
        public bool Wallet(int activeSeconds, int source, double amount, double balance)
        {
            lock (_gate)
            {
                if (_closed || activeSeconds < 0 || activeSeconds / 60 < _minute || source < 0 || source > 6 ||
                    !Money(amount) || !Money(balance)) return Reject(GoldFlag);
                _hasWallet = true;
                AdvanceMinutes(activeSeconds / 60);
                if (_minute == MaxMinutes || !Money(_amounts[source] + amount)) return Reject(GoldFlag);
                _amounts[source] += amount;
                _balance = balance;
                return true;
            }
        }

        private void AdvanceMinutes(int exclusiveEnd)
        {
            if (exclusiveEnd > MaxMinutes) _flags |= GoldFlag;
            while (_minute < exclusiveEnd && _minute < MaxMinutes)
            {
                Row(_gold, "[{0},{1},{2},{3},{4},{5},{6},{7},{8}]", _minute, Cents(_amounts[0]), Cents(_amounts[1]),
                    Cents(_amounts[2]), Cents(_amounts[3]), Cents(_amounts[4]), Cents(_amounts[5]), Cents(_amounts[6]), Cents(_balance));
                Array.Clear(_amounts, 0, _amounts.Length);
                _minute++;
            }
        }

        /// <summary>Distinguish the starting level of a loaded game from a newly reached level or height.</summary>
        public bool Growth(int activeMs, int run, int map, int level, int heightDm, bool initial)
        {
            lock (_gate)
            {
                if (_closed || activeMs < _lastGrowth || !Context(run, map) || !Size(level, heightDm) ||
                    _growthCount >= MaxGrowth) return Reject(GrowthFlag);
                Row(_growth, "[{0},{1},{2},{3},{4},{5}]", activeMs, run, map, level, heightDm, initial ? 1 : 0);
                _lastGrowth = activeMs;
                _growthCount++;
                return true;
            }
        }

        /// <summary>Record a terminal snapshot. Progress is in basis points, or -1 if unavailable.</summary>
        public bool RunEnded(int activeMs, int run, int map, int x, int z, int level, int heightDm,
            int progressBps, GcpRunEndReason reason)
        {
            lock (_gate)
            {
                if (_closed || activeMs < _lastEnd || !Context(run, map) || !Position(x) || !Position(z) ||
                    !Size(level, heightDm) || progressBps < -1 || progressBps > 10000 ||
                    (int)reason < 1 || (int)reason > 7 || _endCount >= MaxEnds) return Reject(EndFlag);
                Row(_ends, "[{0},{1},{2},{3},{4},{5},{6},{7},{8}]", activeMs, run, map, x, z, level, heightDm, progressBps, (int)reason);
                _lastEnd = activeMs;
                _endCount++;
                return true;
            }
        }

        public void MarkMenuExit()
        {
            lock (_gate) if (!_closed) _menuExit = true;
        }

        internal string Finish(string summary, int seconds)
        {
            if (_hasWallet && _minute < MaxMinutes)
                AdvanceMinutes(Math.Max(_minute + 1, seconds == 0 ? 1 : (seconds - 1) / 60 + 1));
            string result = new StringBuilder(summary.Length + 160 + _points.Length + _skills.Length +
                _gold.Length + _growth.Length + _ends.Length)
                .Append(summary, 0, summary.Length - 1)
                .Append(",\"build_type\":\"").Append(_development ? "development" : "release")
                .Append("\",\"exit_reason\":\"").Append(_menuExit ? "menu" : "application")
                .Append("\",\"truncated\":").Append(_flags.ToString(CultureInfo.InvariantCulture))
                .Append(",\"route\":[").Append(_points).Append("],\"skills\":[").Append(_skills)
                .Append("],\"gold_minutes\":[").Append(_gold).Append("],\"growth\":[").Append(_growth)
                .Append("],\"run_ends\":[").Append(_ends).Append("]}").ToString();
            Discard();
            return result;
        }

        internal void Discard()
        {
            _closed = true;
            _points.Clear();
            _skills.Clear();
            _gold.Clear();
            _growth.Clear();
            _ends.Clear();
            Array.Clear(_amounts, 0, _amounts.Length);
            _balance = 0;
        }
    }
}
