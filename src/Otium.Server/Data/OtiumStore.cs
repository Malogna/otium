using System.Globalization;
using Microsoft.Data.Sqlite;
using Otium.Core.Accounts;

namespace Otium.Server.Data;

/// <summary>
/// A person's account: the balance, referral code and pool worker belong here, so they survive reinstalls and
/// can be shared by several computers. <paramref name="MergedInto"/> is set when this account was folded into
/// another one (someone signed in with an email that already had an account). <paramref name="DeletedAt"/> is set
/// when the user deleted the account: the row stays, anonymized, so its money records still add up.
/// </summary>
public sealed record AccountRecord(
    string AccountId,
    string WorkerId,
    string? PoolWallet,
    string? OwnWallet,
    string Code,
    string? Email,
    string? ReferredByCode,
    DateTimeOffset? ReferredAt,
    DateTimeOffset? FeeFreeUntil,
    bool Verified,
    DateTimeOffset? LastCheckedAt,
    string? MergedInto,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeletedAt = null)
{
    public bool IsBalanceAccount => OwnWallet is null;
}

/// <summary>One computer signed in to an account, authenticated by its own random secret.</summary>
public sealed record DeviceRecord(string DeviceId, string SecretHash, string AccountId, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt);

public static class LedgerKinds
{
    public const string Earning = "earning";
    public const string Referral = "referral";
    public const string Cashout = "cashout";
    public const string Refund = "refund";
    public const string Adjustment = "adjustment";
}

/// <param name="Micros">Amount in millionths of a US dollar; negative for debits.</param>
/// <param name="AvailableAt">When the amount can be cashed out (credits are held for a while).</param>
public sealed record LedgerEntry(long Id, string AccountId, string Kind, long Micros, DateTimeOffset CreatedAt, DateTimeOffset AvailableAt, string? Reference);

public sealed record CashoutRecord(
    string Id,
    string AccountId,
    string Method,
    string Destination,
    long Micros,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ProviderReference,
    string? Note,
    int Attempts);

/// <summary>A bandwidth usage report as received, with what was credited for it.</summary>
/// <summary>Mysterium's registration fee Otium paid for one node (see MystSponsorService).</summary>
public sealed record MystSponsorshipRecord(
    string Identity,
    string ChannelAddress,
    string AccountId,
    string DeviceId,
    string Ip,
    decimal AmountMyst,
    string TransactionId,
    DateTimeOffset CreatedAt);

public sealed record BandwidthReportRecord(
    string DeviceId,
    long Seq,
    string AccountId,
    string Ip,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    long Bytes,
    double Seconds,
    long CreditedBytes,
    long CreditedMicros,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record BalanceTotals(long AvailableMicros, long PendingMicros, long LifetimeMicros, long ReferralMicros);

/// <param name="Salt">Random per-code salt so a leaked database doesn't reveal codes by lookup.</param>
public sealed record EmailCodeRecord(long Id, string Email, string DeviceId, string CodeHash, string Salt, DateTimeOffset ExpiresAt, int Attempts, bool Used, DateTimeOffset CreatedAt);

/// <summary>
/// SQLite persistence for accounts, devices, the money ledger, cash-outs, sign-in codes and crediting progress.
/// Money is stored as integer micro-dollars so balances never drift through floating-point rounding.
/// </summary>
public sealed class OtiumStore
{
    public const long MicrosPerDollar = 1_000_000;
    private const int SchemaVersion = 18;

    private readonly string _connectionString;

    public OtiumStore(string connectionString)
    {
        _connectionString = connectionString;
        Migrate();
    }

    // ---------- schema ----------

    private void Migrate()
    {
        Execute("PRAGMA journal_mode = WAL;");
        var version = Scalar<long>("PRAGMA user_version");
        if (version >= SchemaVersion)
            return;

        // Version 1 (before sign-in) kept one row per device with the account data inline.
        var hasV1 = version == 0 && Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = 'worker_id'") > 0;
        if (hasV1)
            Execute("ALTER TABLE devices RENAME TO devices_v1;");

        Execute("""
            CREATE TABLE IF NOT EXISTS accounts (
                account_id      TEXT PRIMARY KEY,
                worker_id       TEXT NOT NULL UNIQUE,
                pool_wallet     TEXT NULL,
                own_wallet      TEXT NULL,
                code            TEXT NOT NULL UNIQUE,
                email           TEXT NULL UNIQUE,
                referred_by     TEXT NULL,
                referred_at     TEXT NULL,
                fee_free_until  TEXT NULL,
                verified        INTEGER NOT NULL DEFAULT 0,
                last_checked_at TEXT NULL,
                merged_into     TEXT NULL,
                created_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_accounts_referred_by ON accounts(referred_by);
            CREATE INDEX IF NOT EXISTS ix_accounts_wallet ON accounts(own_wallet);
            CREATE INDEX IF NOT EXISTS ix_accounts_pool ON accounts(pool_wallet);

            CREATE TABLE IF NOT EXISTS devices (
                device_id    TEXT PRIMARY KEY,
                secret_hash  TEXT NOT NULL,
                account_id   TEXT NOT NULL,
                created_at   TEXT NOT NULL,
                last_seen_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_devices_account ON devices(account_id);

            CREATE TABLE IF NOT EXISTS pool_wallets (
                address    TEXT PRIMARY KEY,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ledger (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id   TEXT NOT NULL,
                kind         TEXT NOT NULL,
                micros       INTEGER NOT NULL,
                created_at   TEXT NOT NULL,
                available_at TEXT NOT NULL,
                reference    TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS cashouts (
                id                 TEXT PRIMARY KEY,
                account_id         TEXT NOT NULL,
                method             TEXT NOT NULL,
                destination        TEXT NOT NULL,
                micros             INTEGER NOT NULL,
                status             TEXT NOT NULL,
                created_at         TEXT NOT NULL,
                updated_at         TEXT NOT NULL,
                provider_reference TEXT NULL,
                note               TEXT NULL,
                attempts           INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_cashouts_status ON cashouts(status);

            CREATE TABLE IF NOT EXISTS worker_progress (
                worker_id  TEXT PRIMARY KEY,
                last_ts_ms INTEGER NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS email_codes (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                email      TEXT NOT NULL,
                device_id  TEXT NOT NULL,
                code_hash  TEXT NOT NULL,
                salt       TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                attempts   INTEGER NOT NULL DEFAULT 0,
                used       INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_email_codes_email ON email_codes(email);
            """);

        if (hasV1)
        {
            Execute("""
                INSERT INTO accounts (account_id, worker_id, pool_wallet, own_wallet, code, email, referred_by, referred_at,
                                      fee_free_until, verified, last_checked_at, merged_into, created_at)
                SELECT device_id, worker_id, pool_wallet, own_wallet, code, NULL, referred_by, referred_at,
                       fee_free_until, verified, last_checked_at, NULL, created_at FROM devices_v1;
                INSERT INTO devices (device_id, secret_hash, account_id, created_at, last_seen_at)
                SELECT device_id, secret_hash, device_id, created_at, created_at FROM devices_v1;
                DROP TABLE devices_v1;
                """);
            // Ledger and cash-outs were keyed by device id, which became the account id above.
            if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('ledger') WHERE name = 'device_id'") > 0)
                Execute("ALTER TABLE ledger RENAME COLUMN device_id TO account_id;");
            if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('cashouts') WHERE name = 'device_id'") > 0)
                Execute("ALTER TABLE cashouts RENAME COLUMN device_id TO account_id;");
        }

        Execute("""
            CREATE INDEX IF NOT EXISTS ix_ledger_account ON ledger(account_id);
            CREATE INDEX IF NOT EXISTS ix_cashouts_account ON cashouts(account_id);

            -- Version 3: bandwidth sharing. One row per usage report a computer sends (idempotent by device + sequence).
            CREATE TABLE IF NOT EXISTS bandwidth_reports (
                device_id       TEXT NOT NULL,
                seq             INTEGER NOT NULL,
                account_id      TEXT NOT NULL,
                ip              TEXT NOT NULL,
                period_start    TEXT NOT NULL,
                period_end      TEXT NOT NULL,
                bytes           INTEGER NOT NULL,
                seconds         REAL NOT NULL,
                credited_bytes  INTEGER NOT NULL,
                credited_micros INTEGER NOT NULL,
                status          TEXT NOT NULL,
                created_at      TEXT NOT NULL,
                PRIMARY KEY (device_id, seq)
            );
            CREATE INDEX IF NOT EXISTS ix_bandwidth_ip ON bandwidth_reports(ip, period_end);
            CREATE INDEX IF NOT EXISTS ix_bandwidth_account ON bandwidth_reports(account_id);
            """);

        // Version 4: account deletion. A deleted account keeps its (anonymized) row and money records.
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'deleted_at'") == 0)
            Execute("ALTER TABLE accounts ADD COLUMN deleted_at TEXT NULL;");

        // Version 5: Mysterium registration fees Otium paid for users' nodes. Amounts in micro-MYST.
        Execute("""
            CREATE TABLE IF NOT EXISTS myst_sponsorships (
                identity     TEXT PRIMARY KEY,
                channel      TEXT NOT NULL,
                account_id   TEXT NOT NULL,
                device_id    TEXT NOT NULL,
                ip           TEXT NOT NULL,
                amount_micro INTEGER NOT NULL,
                tx           TEXT NOT NULL,
                created_at   TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_myst_account ON myst_sponsorships(account_id);
            CREATE INDEX IF NOT EXISTS ix_myst_device ON myst_sponsorships(device_id);
            CREATE INDEX IF NOT EXISTS ix_myst_ip ON myst_sponsorships(ip, created_at);
            """);

        // Version 6: real numbers for the website. Opt-in earnings reports (one row per device, report and processor or
        // graphics card) and what the pools have paid each account's own address.
        Execute("""
            CREATE TABLE IF NOT EXISTS earnings_reports (
                device_id       TEXT NOT NULL,
                seq             INTEGER NOT NULL,
                kind            TEXT NOT NULL,
                account_id      TEXT NOT NULL,
                model           TEXT NULL,
                period_start    TEXT NOT NULL,
                period_end      TEXT NOT NULL,
                seconds         REAL NOT NULL,
                user_usd        REAL NOT NULL,
                electricity_usd REAL NOT NULL,
                created_at      TEXT NOT NULL,
                PRIMARY KEY (device_id, seq, kind)
            );
            CREATE INDEX IF NOT EXISTS ix_earnings_end ON earnings_reports(period_end);
            CREATE INDEX IF NOT EXISTS ix_earnings_account ON earnings_reports(account_id);

            CREATE TABLE IF NOT EXISTS pool_payouts (
                account_id       TEXT PRIMARY KEY,
                coin             TEXT NOT NULL,
                paid             REAL NOT NULL,
                paid_usd         REAL NOT NULL,
                rewarded_30d_usd REAL NOT NULL,
                checked_at       TEXT NOT NULL
            );
            """);

        // Version 7: problem reports users send from the app, kept so support can look them up by reference.
        Execute("""
            CREATE TABLE IF NOT EXISTS problem_reports (
                reference   TEXT PRIMARY KEY,
                account_id  TEXT NOT NULL,
                device_id   TEXT NOT NULL,
                app_version TEXT NOT NULL,
                platform    TEXT NOT NULL,
                note        TEXT NULL,
                details     TEXT NOT NULL,
                created_at  TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_problem_device ON problem_reports(device_id, created_at);
            CREATE INDEX IF NOT EXISTS ix_problem_account ON problem_reports(account_id);
            """);

        // Version 8: invite links opened on an internet connection (a keyed hash of it), so Otium installed there fills
        // in the code; and the server's own random keys.
        Execute("""
            CREATE TABLE IF NOT EXISTS invite_clicks (
                network    TEXT PRIMARY KEY,
                code       TEXT NOT NULL,
                clicked_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS server_secrets (
                name  TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """);

        // Version 9: the internet connections an account's computers used lately (keyed hashes), so nobody can invite
        // themselves from their own connection; and what referred friends' apps say they mined for their inviter.
        Execute("""
            CREATE TABLE IF NOT EXISTS account_networks (
                account_id TEXT NOT NULL,
                network    TEXT NOT NULL,
                seen_at    TEXT NOT NULL,
                PRIMARY KEY (account_id, network)
            );
            CREATE INDEX IF NOT EXISTS ix_account_networks_network ON account_networks(network);
            CREATE TABLE IF NOT EXISTS referral_shares (
                device_id  TEXT PRIMARY KEY,
                account_id TEXT NOT NULL,
                usd        REAL NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_referral_shares_account ON referral_shares(account_id);
            """);

        // Version 10: when the pools last showed each computer's miners working, on the user's own address ("own") and
        // on Otium's fee address ("fee"), so computers that mine but never send Otium's fee slice stand out.
        Execute("""
            CREATE TABLE IF NOT EXISTS worker_sightings (
                worker     TEXT NOT NULL,
                place      TEXT NOT NULL,
                first_seen TEXT NOT NULL,
                last_seen  TEXT NOT NULL,
                PRIMARY KEY (worker, place)
            );
            """);

        // Version 11: how long each computer's processor and graphics card have mined in all (seconds, as its app reports
        // with the account check-in). Only ever grows; the signed fee grant carries it back, so deleting or editing the
        // app's ledger doesn't move its fee cycle back before Otium's slice.
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = 'cpu_mined_seconds'") == 0)
            Execute("ALTER TABLE devices ADD COLUMN cpu_mined_seconds REAL NOT NULL DEFAULT 0;");
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = 'gpu_mined_seconds'") == 0)
            Execute("ALTER TABLE devices ADD COLUMN gpu_mined_seconds REAL NOT NULL DEFAULT 0;");
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = 'mined_reported_at'") == 0)
            Execute("ALTER TABLE devices ADD COLUMN mined_reported_at TEXT NULL;");

        // Version 12: payout addresses and computers that already joined through an invite (keyed hashes, see
        // ReferralRedemptions). Kept when the account is deleted, so deleting it and joining again doesn't repeat the invite.
        Execute("""
            CREATE TABLE IF NOT EXISTS referral_redemptions (
                key         TEXT PRIMARY KEY,
                account_id  TEXT NOT NULL,
                redeemed_at TEXT NOT NULL
            );
            """);

        // Version 13: the payout address each pool payout was read for, so the website counts an address once however
        // many accounts share it. Rows from before have none until the next pool check fills it in.
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('pool_payouts') WHERE name = 'address'") == 0)
            Execute("ALTER TABLE pool_payouts ADD COLUMN address TEXT NULL;");
        // Also version 13: Otium's internet-sharing fee. The payouts it's owed on (each route's Tempo deposit address, used
        // once a transfer to it shows up), the exact fee payments the server asked apps for, and how far Tempo was read.
        Execute("""
            CREATE TABLE IF NOT EXISTS sharing_routes (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id TEXT NOT NULL,
                deposit    TEXT NOT NULL,
                fee_micro  INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                used_at    TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sharing_routes_account ON sharing_routes(account_id);
            CREATE INDEX IF NOT EXISTS ix_sharing_routes_deposit ON sharing_routes(deposit);
            CREATE TABLE IF NOT EXISTS sharing_fee_payments (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id   TEXT NOT NULL,
                amount_micro INTEGER NOT NULL,
                created_at   TEXT NOT NULL,
                seen_at      TEXT NULL,
                transfer     TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sharing_fee_payments_account ON sharing_fee_payments(account_id);
            CREATE INDEX IF NOT EXISTS ix_sharing_fee_payments_amount ON sharing_fee_payments(amount_micro);
            CREATE TABLE IF NOT EXISTS chain_scans (
                name       TEXT PRIMARY KEY,
                block      INTEGER NOT NULL,
                through_at TEXT NOT NULL
            );
            """);

        // Version 14: the last good price for each coin from the profitability feed, so GPUs keep mining on it through a
        // feed outage (and a server restart during one) instead of every coin being switched off.
        Execute("""
            CREATE TABLE IF NOT EXISTS feed_prices (
                coin_id     INTEGER PRIMARY KEY,
                usd_per_hps REAL NOT NULL,
                updated_at  TEXT NOT NULL
            );
            """);

        // Version 15: for the admin dashboard, when each computer's processor and graphics card last mined (its reported
        // mining time grew) and which app version it runs, plus daily totals of active computers, accounts and miners
        // (counts only: nothing per computer is kept by day).
        foreach (var column in new[] { "cpu_mined_at TEXT NULL", "gpu_mined_at TEXT NULL", "app_version TEXT NULL" })
        {
            if (Scalar<long>($"SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = '{column.Split(' ')[0]}'") == 0)
                Execute($"ALTER TABLE devices ADD COLUMN {column};");
        }
        Execute("""
            CREATE TABLE IF NOT EXISTS daily_activity (
                day        TEXT PRIMARY KEY,
                devices    INTEGER NOT NULL DEFAULT 0,
                accounts   INTEGER NOT NULL DEFAULT 0,
                cpu_mining INTEGER NOT NULL DEFAULT 0,
                gpu_mining INTEGER NOT NULL DEFAULT 0
            );
            """);

        // Version 16: the operator's own test accounts, left out of every count (dashboard and otium.lol).
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'is_test'") == 0)
            Execute("ALTER TABLE accounts ADD COLUMN is_test INTEGER NOT NULL DEFAULT 0;");

        // Version 17: what each computer's processor and graphics card were doing at its last check-in (a word from
        // EngineStateTags), so the admin dashboard can count where computers get stuck.
        foreach (var column in new[] { "cpu_state TEXT NULL", "gpu_state TEXT NULL" })
        {
            if (Scalar<long>($"SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = '{column.Split(' ')[0]}'") == 0)
                Execute($"ALTER TABLE devices ADD COLUMN {column};");
        }

        // Why a processor or graphics card was in an "error…" state (a scrubbed sentence from the app), for the dashboard.
        foreach (var column in new[] { "cpu_reason TEXT NULL", "gpu_reason TEXT NULL" })
        {
            if (Scalar<long>($"SELECT COUNT(*) FROM pragma_table_info('devices') WHERE name = '{column.Split(' ')[0]}'") == 0)
                Execute($"ALTER TABLE devices ADD COLUMN {column};");
        }

        Execute($"PRAGMA user_version = {SchemaVersion};");
    }

    // ---------- accounts ----------

    public AccountRecord? FindAccount(string accountId) => QueryAccount("SELECT * FROM accounts WHERE account_id = $p", accountId);

    public AccountRecord? FindAccountByCode(string code) => QueryAccount("SELECT * FROM accounts WHERE code = $p", code);

    public AccountRecord? FindAccountByWorker(string workerId) => QueryAccount("SELECT * FROM accounts WHERE worker_id = $p", workerId);

    public AccountRecord? FindAccountByEmail(string email) => QueryAccount("SELECT * FROM accounts WHERE email = $p", email);

    /// <summary>Follows merges, so old worker ids and referral codes keep crediting the surviving account.</summary>
    public AccountRecord? Resolve(AccountRecord? account)
    {
        for (var hops = 0; account?.MergedInto is { } next && hops < 10; hops++)
            account = FindAccount(next);
        return account;
    }

    public bool CodeExists(string code) => FindAccountByCode(code) is not null;

    public bool WorkerExists(string workerId) => FindAccountByWorker(workerId) is not null;

    /// <summary>
    /// True when some other account paying out to this address (under any coin: stored wallets are "COIN:address" in
    /// canonical form, or a bare Monero address) has already been referred by anyone.
    /// </summary>
    public bool WalletAlreadyReferred(string address, string exceptAccountId) =>
        Scalar<long>("""
            SELECT COUNT(*) FROM accounts
            WHERE substr(own_wallet, instr(own_wallet, ':') + 1) = $a AND referred_by IS NOT NULL AND account_id <> $d
            """, ("$a", address), ("$d", exceptAccountId)) > 0;

    /// <summary>True when another active (non-merged, non-deleted) account uses the same payout address.</summary>
    public bool HasOtherActiveAccountWithWallet(string ownWallet, string excludeAccountId)
    {
        var colon = ownWallet.IndexOf(':');
        var address = colon >= 0 ? ownWallet[(colon + 1)..] : ownWallet;
        return Scalar<long>("""
            SELECT COUNT(*) FROM accounts
            WHERE substr(own_wallet, instr(own_wallet, ':') + 1) = $a
              AND merged_into IS NULL AND deleted_at IS NULL AND account_id <> $d
            """, ("$a", address), ("$d", excludeAccountId)) > 0;
    }

    public IReadOnlyList<AccountRecord> FindReferees(string code) =>
        QueryAccounts("SELECT * FROM accounts WHERE referred_by = $p AND merged_into IS NULL", ("$p", code));

    /// <summary>
    /// Marks an invited friend verified, only if nobody else did in the meantime: true for the one call that changed it,
    /// so parallel check-ins can't each reward the inviter.
    /// </summary>
    public bool MarkReferralVerified(string accountId, DateTimeOffset now) =>
        Execute("UPDATE accounts SET verified = 1, last_checked_at = $t WHERE account_id = $a AND verified = 0",
            ("$a", accountId), ("$t", Format(now))) == 1;

    /// <summary>Notes when an invited friend's mining was last checked (without changing whether they're verified).</summary>
    public void MarkReferralChecked(string accountId, DateTimeOffset now) =>
        Execute("UPDATE accounts SET last_checked_at = $t WHERE account_id = $a", ("$a", accountId), ("$t", Format(now)));

    public void SetFeeFreeUntil(string accountId, DateTimeOffset? until) =>
        Execute("UPDATE accounts SET fee_free_until = $f WHERE account_id = $a", ("$a", accountId), ("$f", Format(until)));

    /// <summary>Verified friends per referral code who joined since <paramref name="since"/>.</summary>
    public IReadOnlyList<(string Code, long Friends)> VerifiedReferralsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT referred_by, COUNT(*) FROM accounts
            WHERE referred_by IS NOT NULL AND merged_into IS NULL AND verified = 1 AND referred_at >= $s
            GROUP BY referred_by
            """;
        cmd.Parameters.AddWithValue("$s", Format(since));
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, long)>();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetInt64(1)));
        return result;
    }

    public void Upsert(AccountRecord r) =>
        Execute("""
            INSERT INTO accounts (account_id, worker_id, pool_wallet, own_wallet, code, email, referred_by, referred_at,
                                  fee_free_until, verified, last_checked_at, merged_into, created_at)
            VALUES ($id, $worker, $pool, $wallet, $code, $email, $by, $at, $free, $verified, $checked, $merged, $created)
            ON CONFLICT(account_id) DO UPDATE SET
                pool_wallet = excluded.pool_wallet,
                own_wallet = excluded.own_wallet,
                email = excluded.email,
                referred_by = excluded.referred_by,
                referred_at = excluded.referred_at,
                fee_free_until = excluded.fee_free_until,
                verified = MAX(accounts.verified, excluded.verified), -- once verified, a stale record written back can't undo it
                last_checked_at = excluded.last_checked_at,
                merged_into = excluded.merged_into;
            """,
            ("$id", r.AccountId), ("$worker", r.WorkerId), ("$pool", r.PoolWallet), ("$wallet", r.OwnWallet), ("$code", r.Code),
            ("$email", r.Email), ("$by", r.ReferredByCode), ("$at", Format(r.ReferredAt)), ("$free", Format(r.FeeFreeUntil)),
            ("$verified", r.Verified ? 1 : 0), ("$checked", Format(r.LastCheckedAt)), ("$merged", r.MergedInto), ("$created", Format(r.CreatedAt)));

    /// <summary>
    /// Folds <paramref name="from"/> into <paramref name="into"/>: money, cash-outs and devices move, and the old
    /// account remembers where it went so its worker id and referral code keep crediting the right place.
    /// </summary>
    public void MergeAccount(string from, string into)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ledger   SET account_id = $into WHERE account_id = $from;
            UPDATE cashouts SET account_id = $into WHERE account_id = $from;
            UPDATE devices  SET account_id = $into WHERE account_id = $from;
            UPDATE accounts SET merged_into = $into, email = NULL WHERE account_id = $from;
            """;
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$into", into);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Accounts folded into this one (directly or through other merged accounts).</summary>
    public IReadOnlyList<AccountRecord> MergedAccounts(string accountId)
    {
        var result = new List<AccountRecord>();
        var pending = new Queue<string>([accountId]);
        while (pending.Count > 0 && result.Count < 1000)
        {
            foreach (var merged in QueryAccounts("SELECT * FROM accounts WHERE merged_into = $p", ("$p", pending.Dequeue())))
            {
                result.Add(merged);
                pending.Enqueue(merged.AccountId);
            }
        }
        return result;
    }

    /// <summary>
    /// Deletes an account at the user's request, keeping what bookkeeping needs. Ledger and cash-out rows stay so
    /// totals and the operator's records still add up, but nothing in them points to the person any more: the email,
    /// pool worker id, referral code and wallets are dropped, computers (and their secrets) and sign-in codes are
    /// removed, cash-out destinations are masked and bandwidth reports lose their IP address and computer id. Accounts
    /// folded into this one earlier are anonymized too, since their worker ids and codes lead here. Friends this
    /// account invited keep their history and fee-free time but no longer point to it, and its own link to whoever
    /// invited it is dropped (the referrer's past rewards stay in their ledger).
    /// </summary>
    /// <returns>False (and nothing changed) when a cash-out is still open.</returns>
    public bool AnonymizeAccount(string accountId, Func<string, string, string> maskDestination, DateTimeOffset now)
    {
        var ids = new List<string> { accountId };
        ids.AddRange(MergedAccounts(accountId).Select(a => a.AccountId));

        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);

        long Run(string sql, params (string Name, object? Value)[] parameters)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            Bind(cmd, parameters);
            return cmd.ExecuteNonQuery();
        }

        List<string[]> Rows(string sql, params (string Name, object? Value)[] parameters)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            Bind(cmd, parameters);
            using var r = cmd.ExecuteReader();
            var rows = new List<string[]>();
            while (r.Read())
                rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetString(i)).ToArray());
            return rows;
        }

        // Checked again inside the transaction, so a cash-out requested a moment ago can't be orphaned.
        var open = Rows("SELECT id FROM cashouts WHERE account_id = $a AND status IN ('queued','review','sending')", ("$a", accountId));
        if (open.Count > 0)
        {
            tx.Rollback();
            return false;
        }

        foreach (var id in ids)
        {
            var account = Rows("SELECT worker_id, code, COALESCE(email, '') FROM accounts WHERE account_id = $a", ("$a", id)).Single();
            var (worker, code, email) = (account[0], account[1], account[2]);
            var tombstone = $"deleted-{id}";

            Run("UPDATE accounts SET referred_by = NULL WHERE referred_by = $code", ("$code", code));
            // Crediting progress is keyed by worker id ("kx:<coin>:" + worker for Kryptex).
            Run("DELETE FROM worker_progress WHERE worker_id = $w OR worker_id LIKE '%:' || $w", ("$w", worker));
            Run("DELETE FROM email_codes WHERE email = $e OR device_id IN (SELECT device_id FROM devices WHERE account_id = $a)",
                ("$e", email), ("$a", id));
            Run("DELETE FROM worker_sightings WHERE worker IN (SELECT substr(device_id, 1, 8) FROM devices WHERE account_id = $a)", ("$a", id));
            Run("DELETE FROM devices WHERE account_id = $a", ("$a", id));
            Run("""
                UPDATE accounts SET worker_id = $t, code = $t, email = NULL, pool_wallet = NULL, own_wallet = NULL,
                    referred_by = NULL, referred_at = NULL, deleted_at = $now
                WHERE account_id = $a
                """, ("$t", tombstone), ("$now", Format(now)), ("$a", id));

            foreach (var cashout in Rows("SELECT id, method, destination FROM cashouts WHERE account_id = $a", ("$a", id)))
                Run("UPDATE cashouts SET destination = $d WHERE id = $id", ("$d", maskDestination(cashout[1], cashout[2])), ("$id", cashout[0]));

            // The record of a paid Mysterium fee stays (it's Otium's spending), without the computer or connection.
            Run("UPDATE myst_sponsorships SET device_id = $t, ip = '' WHERE account_id = $a", ("$t", tombstone), ("$a", id));

            // Earnings statistics the user chose to share, and what the pools paid their address, go with the account.
            Run("DELETE FROM earnings_reports WHERE account_id = $a", ("$a", id));
            Run("DELETE FROM problem_reports WHERE account_id = $a", ("$a", id));
            Run("DELETE FROM account_networks WHERE account_id = $a", ("$a", id));
            // Which addresses and computers already joined through an invite stays (as keyed hashes), no longer tied to
            // the account: deleting it mustn't make the invite usable again.
            Run("UPDATE referral_redemptions SET account_id = '' WHERE account_id = $a", ("$a", id));
            Run("DELETE FROM referral_shares WHERE account_id = $a", ("$a", id));
            Run("DELETE FROM pool_payouts WHERE account_id = $a", ("$a", id));

            // A new random id per computer keeps (device, sequence) unique if this computer starts sharing again.
            foreach (var device in Rows("SELECT DISTINCT device_id FROM bandwidth_reports WHERE account_id = $a", ("$a", id)))
                Run("UPDATE bandwidth_reports SET device_id = $t, ip = '' WHERE account_id = $a AND device_id = $d",
                    ("$t", $"deleted-{Guid.NewGuid():N}"), ("$a", id), ("$d", device[0]));
        }

        tx.Commit();
        return true;
    }

    // ---------- devices ----------

    public DeviceRecord? FindDevice(string deviceId) => QueryDevices("SELECT * FROM devices WHERE device_id = $p", ("$p", deviceId)).FirstOrDefault();

    public IReadOnlyList<DeviceRecord> DevicesFor(string accountId) =>
        QueryDevices("SELECT * FROM devices WHERE account_id = $p ORDER BY created_at", ("$p", accountId));

    private IReadOnlyList<DeviceRecord> QueryDevices(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceRecord>();
        while (r.Read())
        {
            list.Add(new DeviceRecord(
                r.GetString(r.GetOrdinal("device_id")),
                r.GetString(r.GetOrdinal("secret_hash")),
                r.GetString(r.GetOrdinal("account_id")),
                Parse(r.GetString(r.GetOrdinal("created_at"))),
                Parse(r.GetString(r.GetOrdinal("last_seen_at")))));
        }
        return list;
    }

    public void Upsert(DeviceRecord d)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        var previous = Seen(connection, tx, d.DeviceId);
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO devices (device_id, secret_hash, account_id, created_at, last_seen_at)
                VALUES ($id, $secret, $account, $created, $seen)
                ON CONFLICT(device_id) DO UPDATE SET account_id = excluded.account_id, last_seen_at = excluded.last_seen_at;
                """;
            Bind(cmd, [("$id", d.DeviceId), ("$secret", d.SecretHash), ("$account", d.AccountId), ("$created", Format(d.CreatedAt)), ("$seen", Format(d.LastSeenAt))]);
            cmd.ExecuteNonQuery();
        }
        CountActiveDay(connection, tx, d.DeviceId, d.AccountId, previous?.LastSeen, d.LastSeenAt);
        tx.Commit();
    }

    /// <summary>
    /// Records that a computer checked in, at most once per <paramref name="every"/> (the app checks in every minute;
    /// "online now" on the admin dashboard needs only a few minutes' precision, so most check-ins write nothing), with
    /// the app version it sent (null from apps before 0.1.1). Its first check-in of a UTC day counts it, and its account,
    /// in the day's totals.
    /// </summary>
    public void TouchDevice(string deviceId, DateTimeOffset now, TimeSpan every, string? appVersion = null)
    {
        using var connection = Open();
        // Most check-ins change nothing: look before taking the write lock, then look again under it.
        bool Needed((string AccountId, DateTimeOffset LastSeen, string? AppVersion) s) =>
            s.LastSeen < now - every || (appVersion is not null && appVersion != s.AppVersion);
        if (Seen(connection, null, deviceId) is not { } before || !Needed(before))
            return;
        using var tx = connection.BeginTransaction(deferred: false);
        if (Seen(connection, tx, deviceId) is not { } seen || !Needed(seen))
            return;
        var touch = seen.LastSeen < now - every;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE devices SET last_seen_at = $n, app_version = COALESCE($v, app_version) WHERE device_id = $d";
            Bind(cmd, [("$n", Format(touch ? now : seen.LastSeen)), ("$v", appVersion), ("$d", deviceId)]);
            cmd.ExecuteNonQuery();
        }
        if (touch)
            CountActiveDay(connection, tx, deviceId, seen.AccountId, seen.LastSeen, now);
        tx.Commit();
    }

    private static (string AccountId, DateTimeOffset LastSeen, string? AppVersion)? Seen(SqliteConnection connection, SqliteTransaction? tx, string deviceId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT account_id, last_seen_at, app_version FROM devices WHERE device_id = $d";
        Bind(cmd, [("$d", deviceId)]);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), Parse(r.GetString(1)), r.IsDBNull(2) ? null : r.GetString(2)) : null;
    }

    /// <summary>
    /// The first time a computer is seen on a UTC day, adds it to that day's active computers, and its account to the
    /// day's active accounts unless another of the account's computers was already seen that day.
    /// </summary>
    private static void CountActiveDay(SqliteConnection connection, SqliteTransaction tx, string deviceId, string accountId, DateTimeOffset? previous, DateTimeOffset now)
    {
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        if (previous >= dayStart || IsTestAccount(connection, tx, accountId))
            return;
        long others;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COUNT(*) FROM devices WHERE account_id = $a AND device_id <> $d AND last_seen_at >= $s";
            Bind(cmd, [("$a", accountId), ("$d", deviceId), ("$s", Format(dayStart))]);
            others = (long)cmd.ExecuteScalar()!;
        }
        AddToDay(connection, tx, now, "devices", "accounts", others == 0 ? 1 : 0);
    }

    private static bool IsTestAccount(SqliteConnection connection, SqliteTransaction tx, string accountId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM accounts WHERE account_id = $a AND is_test = 1";
        Bind(cmd, [("$a", accountId)]);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    /// <summary>Adds one to a column of the day's totals in <c>daily_activity</c> (and <paramref name="otherAdd"/> to a second one).</summary>
    private static void AddToDay(SqliteConnection connection, SqliteTransaction tx, DateTimeOffset now, string column, string? other = null, long otherAdd = 0)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = other is null
            ? $"INSERT INTO daily_activity (day, {column}) VALUES ($day, 1) ON CONFLICT(day) DO UPDATE SET {column} = {column} + 1"
            : $"INSERT INTO daily_activity (day, {column}, {other}) VALUES ($day, 1, $b) ON CONFLICT(day) DO UPDATE SET {column} = {column} + 1, {other} = {other} + $b";
        Bind(cmd, [("$day", now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$b", otherAdd)]);
        cmd.ExecuteNonQuery();
    }

    public long DeviceCount(string accountId) => Scalar<long>("SELECT COUNT(*) FROM devices WHERE account_id = $a", ("$a", accountId));

    /// <summary>The most mining time (seconds) this computer has reported for its processor and graphics card; zeros if none.</summary>
    public (double Cpu, double Gpu) MiningTime(string deviceId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT cpu_mined_seconds, gpu_mined_seconds FROM devices WHERE device_id = $d";
        Bind(cmd, [("$d", deviceId)]);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetDouble(0), r.GetDouble(1)) : (0, 0);
    }

    /// <summary>
    /// Records the mining time a computer reports (null: not reported). The stored figures only grow, and by no more than
    /// the time since its previous report, since a processor or graphics card can't mine faster than the clock: a
    /// made-up figure can't jump a fee cycle past Otium's slice. The first report is taken as it is.
    /// </summary>
    public (double Cpu, double Gpu) RecordMiningTime(string deviceId, double? cpuSeconds, double? gpuSeconds, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        double cpu, gpu;
        string? reportedAt;
        DateTimeOffset? cpuMinedAt, gpuMinedAt;
        bool isTest;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT d.cpu_mined_seconds, d.gpu_mined_seconds, d.mined_reported_at, d.cpu_mined_at, d.gpu_mined_at, COALESCE(a.is_test, 0)
                FROM devices d LEFT JOIN accounts a ON a.account_id = d.account_id WHERE d.device_id = $d
                """;
            Bind(read, [("$d", deviceId)]);
            using var r = read.ExecuteReader();
            if (!r.Read())
                return (0, 0);
            (cpu, gpu, reportedAt) = (r.GetDouble(0), r.GetDouble(1), r.IsDBNull(2) ? null : r.GetString(2));
            (cpuMinedAt, gpuMinedAt) = (r.IsDBNull(3) ? null : Parse(r.GetString(3)), r.IsDBNull(4) ? null : Parse(r.GetString(4)));
            isTest = r.GetInt64(5) == 1;
        }
        if (cpuSeconds is null && gpuSeconds is null)
            return (cpu, gpu);

        var allowance = reportedAt is null ? double.PositiveInfinity : Math.Max(0, (now - Parse(reportedAt)).TotalSeconds);
        double Next(double stored, double? reported) =>
            reported is { } value && double.IsFinite(value) && value > stored ? Math.Min(value, stored + allowance) : stored;
        var (cpuBefore, gpuBefore) = (cpu, gpu);
        (cpu, gpu) = (Next(cpu, cpuSeconds), Next(gpu, gpuSeconds));

        // Mining now, for the admin dashboard: the time grew since the last report (the first report only sets the start).
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        if (reportedAt is not null && cpu > cpuBefore)
        {
            if (!(cpuMinedAt >= dayStart) && !isTest)
                AddToDay(connection, tx, now, "cpu_mining");
            cpuMinedAt = now;
        }
        if (reportedAt is not null && gpu > gpuBefore)
        {
            if (!(gpuMinedAt >= dayStart) && !isTest)
                AddToDay(connection, tx, now, "gpu_mining");
            gpuMinedAt = now;
        }

        using (var write = connection.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = """
                UPDATE devices SET cpu_mined_seconds = $c, gpu_mined_seconds = $g, mined_reported_at = $n, cpu_mined_at = $cm, gpu_mined_at = $gm
                WHERE device_id = $d
                """;
            Bind(write, [("$c", cpu), ("$g", gpu), ("$n", Format(now)), ("$cm", cpuMinedAt is { } c ? Format(c) : null),
                ("$gm", gpuMinedAt is { } g ? Format(g) : null), ("$d", deviceId)]);
            write.ExecuteNonQuery();
        }
        tx.Commit();
        return (cpu, gpu);
    }

    // ---------- connections and referral shares (anti self-invites; "earned from friends") ----------

    /// <summary>Notes that one of the account's computers used this connection (a keyed hash), at most hourly per connection.</summary>
    public void RecordAccountNetwork(string accountId, string network, DateTimeOffset now) =>
        Execute("""
            INSERT INTO account_networks (account_id, network, seen_at) VALUES ($a, $n, $t)
            ON CONFLICT(account_id, network) DO UPDATE SET seen_at = excluded.seen_at WHERE account_networks.seen_at < $cut
            """, ("$a", accountId), ("$n", network), ("$t", Format(now)), ("$cut", Format(now - TimeSpan.FromHours(1))));

    public bool AccountUsedNetwork(string accountId, string network, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM account_networks WHERE account_id = $a AND network = $n AND seen_at >= $s",
            ("$a", accountId), ("$n", network), ("$s", Format(since))) > 0;

    /// <summary>Whether two accounts' computers used the same connection, both since <paramref name="since"/>.</summary>
    public bool AccountsSharedNetwork(string accountId, string otherAccountId, DateTimeOffset since) =>
        Scalar<long>("""
            SELECT COUNT(*) FROM account_networks a JOIN account_networks b ON a.network = b.network
            WHERE a.account_id = $a AND b.account_id = $b AND a.seen_at >= $s AND b.seen_at >= $s
            """, ("$a", accountId), ("$b", otherAccountId), ("$s", Format(since))) > 0;

    public void DeleteAccountNetworksBefore(DateTimeOffset before) =>
        Execute("DELETE FROM account_networks WHERE seen_at < $b", ("$b", Format(before)));

    /// <summary>A friend's computer's running total of what it mined for its inviter; it never goes down.</summary>
    public void SetReferralShare(string deviceId, string accountId, double usd, DateTimeOffset now) =>
        Execute("""
            INSERT INTO referral_shares (device_id, account_id, usd, updated_at) VALUES ($d, $a, $u, $t)
            ON CONFLICT(device_id) DO UPDATE SET account_id = excluded.account_id, usd = MAX(referral_shares.usd, excluded.usd), updated_at = excluded.updated_at
            """, ("$d", deviceId), ("$a", accountId), ("$u", usd), ("$t", Format(now)));

    /// <summary>
    /// What verified friends who joined with these codes have mined for their owner, by their apps' estimates. Friends
    /// whose pool hasn't shown real mining yet don't count, so made-up friends can't inflate it.
    /// </summary>
    public double ReferralShareTotal(IReadOnlyList<string> codes)
    {
        if (codes.Count == 0)
            return 0;
        var names = codes.Select((_, i) => $"$c{i}").ToArray();
        return Scalar<double>($"""
            SELECT COALESCE(SUM(s.usd), 0) FROM referral_shares s JOIN accounts a ON a.account_id = s.account_id
            WHERE a.referred_by IN ({string.Join(", ", names)}) AND a.verified = 1 AND a.merged_into IS NULL
            """, codes.Select((c, i) => (names[i], (object?)c)).ToArray());
    }

    // ---------- invite links opened (see InviteLinks) ----------

    /// <summary>
    /// Remembers the invite link opened on this network, unless one is already pending there: the first link wins, so a
    /// page that loads someone's link behind its visitors' backs can't replace the friend's link they opened.
    /// </summary>
    public void RecordInviteClick(string network, string code, DateTimeOffset now) =>
        Execute("""
            INSERT INTO invite_clicks (network, code, clicked_at) VALUES ($n, $c, $t)
            ON CONFLICT(network) DO NOTHING
            """, ("$n", network), ("$c", code), ("$t", Format(now)));

    /// <summary>The code last opened on this network since <paramref name="since"/>, or null.</summary>
    public string? InviteClickCode(string network, DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT code FROM invite_clicks WHERE network = $n AND clicked_at >= $s";
        Bind(cmd, [("$n", network), ("$s", Format(since))]);
        return cmd.ExecuteScalar() as string;
    }

    public void DeleteInviteClicksBefore(DateTimeOffset before) =>
        Execute("DELETE FROM invite_clicks WHERE clicked_at < $b", ("$b", Format(before)));

    public long InviteClickCount() => Scalar<long>("SELECT COUNT(*) FROM invite_clicks");

    // ---------- invites already redeemed (see ReferralRedemptions) ----------

    /// <summary>
    /// Records that the payout address or computer behind <paramref name="key"/> joined through an invite, for this
    /// account. False when it already did for another account (the first one keeps it).
    /// </summary>
    public bool ClaimRedemption(string key, string accountId, DateTimeOffset now) =>
        Execute("INSERT INTO referral_redemptions (key, account_id, redeemed_at) VALUES ($k, $a, $t) ON CONFLICT(key) DO NOTHING",
            ("$k", key), ("$a", accountId), ("$t", Format(now))) == 1
        || RedemptionHolder(key) == accountId;

    /// <summary>The account that redeemed an invite with this key ("" once that account was deleted), or null.</summary>
    public string? RedemptionHolder(string key)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT account_id FROM referral_redemptions WHERE key = $k";
        Bind(cmd, [("$k", key)]);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Undoes a claim this account just made, when the invite is refused for another reason after all.</summary>
    public void ReleaseRedemption(string key, string accountId) =>
        Execute("DELETE FROM referral_redemptions WHERE key = $k AND account_id = $a", ("$k", key), ("$a", accountId));

    /// <summary>A random 32-byte key (base64) made the first time it's asked for and kept in the database.</summary>
    public string ServerSecret(string name)
    {
        Execute("INSERT OR IGNORE INTO server_secrets (name, value) VALUES ($n, $v)",
            ("$n", name), ("$v", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))));
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM server_secrets WHERE name = $n";
        Bind(cmd, [("$n", name)]);
        return (string)cmd.ExecuteScalar()!;
    }

    // ---------- email sign-in codes ----------

    public void AddEmailCode(string email, string deviceId, string codeHash, string salt, DateTimeOffset expiresAt, DateTimeOffset now) =>
        Execute("""
            INSERT INTO email_codes (email, device_id, code_hash, salt, expires_at, attempts, used, created_at)
            VALUES ($e, $d, $h, $s, $x, 0, 0, $c)
            """, ("$e", email), ("$d", deviceId), ("$h", codeHash), ("$s", salt), ("$x", Format(expiresAt)), ("$c", Format(now)));

    public long EmailCodesSince(string email, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM email_codes WHERE email = $e AND created_at >= $s", ("$e", email), ("$s", Format(since)));

    public long DeviceEmailCodesSince(string deviceId, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM email_codes WHERE device_id = $d AND created_at >= $s", ("$d", deviceId), ("$s", Format(since)));

    /// <summary>The newest unused, unexpired code for this email requested by this device.</summary>
    public EmailCodeRecord? LatestEmailCode(string email, string deviceId, DateTimeOffset now)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM email_codes
            WHERE email = $e AND device_id = $d AND used = 0 AND expires_at > $now
            ORDER BY id DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$e", email);
        cmd.Parameters.AddWithValue("$d", deviceId);
        cmd.Parameters.AddWithValue("$now", Format(now));
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new EmailCodeRecord(
                r.GetInt64(r.GetOrdinal("id")),
                r.GetString(r.GetOrdinal("email")),
                r.GetString(r.GetOrdinal("device_id")),
                r.GetString(r.GetOrdinal("code_hash")),
                r.GetString(r.GetOrdinal("salt")),
                Parse(r.GetString(r.GetOrdinal("expires_at"))),
                (int)r.GetInt64(r.GetOrdinal("attempts")),
                r.GetInt64(r.GetOrdinal("used")) != 0,
                Parse(r.GetString(r.GetOrdinal("created_at"))))
            : null;
    }

    public void CountEmailCodeAttempt(long id) => Execute("UPDATE email_codes SET attempts = attempts + 1 WHERE id = $id", ("$id", id));

    /// <summary>Wrong tries over every code sent to this email since <paramref name="since"/>.</summary>
    public long EmailCodeAttemptsSince(string email, DateTimeOffset since) =>
        Scalar<long>("SELECT COALESCE(SUM(attempts), 0) FROM email_codes WHERE email = $e AND created_at >= $s", ("$e", email), ("$s", Format(since)));

    /// <summary>Wrong tries over the codes this one computer asked for this email since <paramref name="since"/>.</summary>
    public long EmailCodeAttemptsSince(string email, string deviceId, DateTimeOffset since) =>
        Scalar<long>("SELECT COALESCE(SUM(attempts), 0) FROM email_codes WHERE email = $e AND device_id = $d AND created_at >= $s",
            ("$e", email), ("$d", deviceId), ("$s", Format(since)));

    public void UseEmailCode(long id) => Execute("UPDATE email_codes SET used = 1 WHERE id = $id", ("$id", id));

    // ---------- bandwidth ----------

    public BandwidthReportRecord? FindBandwidthReport(string deviceId, long seq) =>
        QueryBandwidth("SELECT * FROM bandwidth_reports WHERE device_id = $d AND seq = $s", ("$d", deviceId), ("$s", seq)).FirstOrDefault();

    public void AddBandwidthReport(BandwidthReportRecord r) =>
        Execute("""
            INSERT INTO bandwidth_reports (device_id, seq, account_id, ip, period_start, period_end, bytes, seconds,
                                           credited_bytes, credited_micros, status, created_at)
            VALUES ($d, $s, $a, $ip, $ps, $pe, $b, $sec, $cb, $cm, $st, $c)
            """,
            ("$d", r.DeviceId), ("$s", r.Seq), ("$a", r.AccountId), ("$ip", r.Ip), ("$ps", Format(r.PeriodStart)),
            ("$pe", Format(r.PeriodEnd)), ("$b", r.Bytes), ("$sec", r.Seconds), ("$cb", r.CreditedBytes),
            ("$cm", r.CreditedMicros), ("$st", r.Status), ("$c", Format(r.CreatedAt)));

    /// <summary>Bytes already credited to a computer for periods ending after <paramref name="since"/>.</summary>
    public long CreditedBandwidthBytesSince(string deviceId, DateTimeOffset since) =>
        Scalar<long>("SELECT COALESCE(SUM(credited_bytes), 0) FROM bandwidth_reports WHERE device_id = $d AND period_end > $s",
            ("$d", deviceId), ("$s", Format(since)));

    /// <summary>Another computer that was sharing (and paid for it) from this internet connection in the window, if any.</summary>
    public string? OtherSharerOnIp(string ip, string deviceId, DateTimeOffset since) =>
        QueryBandwidth("""
            SELECT * FROM bandwidth_reports WHERE ip = $ip AND device_id <> $d AND period_end > $s AND status <> 'shared-connection'
            ORDER BY period_end DESC LIMIT 1
            """, ("$ip", ip), ("$d", deviceId), ("$s", Format(since))).FirstOrDefault()?.DeviceId;

    public IReadOnlyList<BandwidthReportRecord> BandwidthReportsFor(string accountId) =>
        QueryBandwidth("SELECT * FROM bandwidth_reports WHERE account_id = $a ORDER BY period_start", ("$a", accountId));

    public (long Bytes, long Micros) BandwidthTotals() =>
        QueryBandwidth("SELECT * FROM bandwidth_reports").Aggregate((0L, 0L), (t, r) => (t.Item1 + r.CreditedBytes, t.Item2 + r.CreditedMicros));

    private IReadOnlyList<BandwidthReportRecord> QueryBandwidth(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<BandwidthReportRecord>();
        while (r.Read())
        {
            list.Add(new BandwidthReportRecord(
                r.GetString(r.GetOrdinal("device_id")),
                r.GetInt64(r.GetOrdinal("seq")),
                r.GetString(r.GetOrdinal("account_id")),
                r.GetString(r.GetOrdinal("ip")),
                Parse(r.GetString(r.GetOrdinal("period_start"))),
                Parse(r.GetString(r.GetOrdinal("period_end"))),
                r.GetInt64(r.GetOrdinal("bytes")),
                r.GetDouble(r.GetOrdinal("seconds")),
                r.GetInt64(r.GetOrdinal("credited_bytes")),
                r.GetInt64(r.GetOrdinal("credited_micros")),
                r.GetString(r.GetOrdinal("status")),
                Parse(r.GetString(r.GetOrdinal("created_at")))));
        }
        return list;
    }

    // ---------- problem reports ----------

    public sealed record ProblemReportRecord(string Reference, string AccountId, string DeviceId, string AppVersion, string Platform,
        string? Note, string Details, DateTimeOffset CreatedAt);

    public void AddProblemReport(ProblemReportRecord r) =>
        Execute("""
            INSERT INTO problem_reports (reference, account_id, device_id, app_version, platform, note, details, created_at)
            VALUES ($r, $a, $d, $v, $p, $n, $t, $c)
            """, ("$r", r.Reference), ("$a", r.AccountId), ("$d", r.DeviceId), ("$v", r.AppVersion), ("$p", r.Platform),
            ("$n", r.Note), ("$t", r.Details), ("$c", Format(r.CreatedAt)));

    /// <summary>Characters stored in all problem reports' details and notes.</summary>
    public long ProblemReportCharacters() =>
        Scalar<long>("SELECT COALESCE(SUM(LENGTH(details) + COALESCE(LENGTH(note), 0)), 0) FROM problem_reports");

    public long ProblemReportsSince(string deviceId, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM problem_reports WHERE device_id = $d AND created_at > $s", ("$d", deviceId), ("$s", Format(since)));

    public long AccountProblemReportsSince(string accountId, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM problem_reports WHERE account_id = $a AND created_at > $s", ("$a", accountId), ("$s", Format(since)));

    /// <summary>
    /// Deletes the oldest problem reports until at least <paramref name="characters"/> fewer are stored (or none are left);
    /// returns how many reports went.
    /// </summary>
    public int DeleteOldestProblemReports(long characters)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        var oldest = new List<(string Reference, long Size)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT reference, LENGTH(details) + COALESCE(LENGTH(note), 0) FROM problem_reports ORDER BY created_at, reference";
            using var r = cmd.ExecuteReader();
            long freed = 0;
            while (freed < characters && r.Read())
            {
                oldest.Add((r.GetString(0), r.GetInt64(1)));
                freed += r.GetInt64(1);
            }
        }
        foreach (var (reference, _) in oldest)
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM problem_reports WHERE reference = $r";
            delete.Parameters.AddWithValue("$r", reference);
            delete.ExecuteNonQuery();
        }
        tx.Commit();
        return oldest.Count;
    }

    /// <summary>The newest reports first, without their details (<see cref="FindProblemReport"/> has those).</summary>
    public IReadOnlyList<ProblemReportRecord> ProblemReports(int limit = 50) =>
        QueryProblemReports("SELECT reference, account_id, device_id, app_version, platform, note, '' AS details, created_at FROM problem_reports ORDER BY created_at DESC LIMIT $l",
            ("$l", limit));

    public ProblemReportRecord? FindProblemReport(string reference) =>
        QueryProblemReports("SELECT * FROM problem_reports WHERE reference = $r", ("$r", reference)).FirstOrDefault();

    public IReadOnlyList<ProblemReportRecord> ProblemReportsFor(string accountId) =>
        QueryProblemReports("SELECT * FROM problem_reports WHERE account_id = $a ORDER BY created_at", ("$a", accountId));

    private IReadOnlyList<ProblemReportRecord> QueryProblemReports(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<ProblemReportRecord>();
        while (r.Read())
        {
            list.Add(new ProblemReportRecord(
                r.GetString(r.GetOrdinal("reference")), r.GetString(r.GetOrdinal("account_id")), r.GetString(r.GetOrdinal("device_id")),
                r.GetString(r.GetOrdinal("app_version")), r.GetString(r.GetOrdinal("platform")),
                r.IsDBNull(r.GetOrdinal("note")) ? null : r.GetString(r.GetOrdinal("note")),
                r.GetString(r.GetOrdinal("details")), Parse(r.GetString(r.GetOrdinal("created_at")))));
        }
        return list;
    }

    // ---------- real earnings (opt-in reports, pool payouts) ----------

    /// <summary>Deletes everything a computer shared for the real-earnings figures (the user withdrew their consent).</summary>
    public void DeleteEarningsReports(string deviceId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM earnings_reports WHERE device_id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId);
        cmd.ExecuteNonQuery();
    }

    public enum EarningsReportOutcome
    {
        Stored,

        /// <summary>This report (device and sequence) was already stored: a retry, kept once.</summary>
        AlreadyStored,

        /// <summary>
        /// Another report of this computer already covers part of this period for the same kind of device. The app's
        /// reports follow on from each other, so only a forged one overlaps: counting it would add the same hours twice.
        /// </summary>
        Overlaps,
    }

    /// <summary>Stores a report's rows unless it's a retry or overlaps an earlier report (see <see cref="EarningsReportOutcome"/>).</summary>
    public EarningsReportOutcome AddEarningsReport(string deviceId, string accountId, EarningsReport report, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using (var seen = connection.CreateCommand())
        {
            seen.Transaction = tx;
            seen.CommandText = "SELECT COUNT(*) FROM earnings_reports WHERE device_id = $d AND seq = $s";
            Bind(seen, [("$d", deviceId), ("$s", report.Sequence)]);
            if ((long)seen.ExecuteScalar()! > 0)
                return EarningsReportOutcome.AlreadyStored;
        }
        foreach (var kind in report.Devices.Select(d => d.Kind).Distinct())
        {
            using var overlap = connection.CreateCommand();
            overlap.Transaction = tx;
            overlap.CommandText = """
                SELECT COUNT(*) FROM earnings_reports
                WHERE device_id = $d AND kind = $k AND seq <> $s AND period_start < $pe AND period_end > $ps
                """;
            Bind(overlap, [("$d", deviceId), ("$k", kind), ("$s", report.Sequence), ("$ps", Format(report.PeriodStart)), ("$pe", Format(report.PeriodEnd))]);
            if ((long)overlap.ExecuteScalar()! > 0)
                return EarningsReportOutcome.Overlaps;
        }

        foreach (var device in report.Devices)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO earnings_reports (device_id, seq, kind, account_id, model, period_start, period_end,
                                                        seconds, user_usd, electricity_usd, created_at)
                VALUES ($d, $s, $k, $a, $m, $ps, $pe, $sec, $u, $e, $c)
                """;
            Bind(cmd, [("$d", deviceId), ("$s", report.Sequence), ("$k", device.Kind), ("$a", accountId), ("$m", device.Model),
                ("$ps", Format(report.PeriodStart)), ("$pe", Format(report.PeriodEnd)), ("$sec", device.EarningSeconds),
                ("$u", device.UserUsd), ("$e", device.ElectricityUsd), ("$c", Format(now))]);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return EarningsReportOutcome.Stored;
    }

    /// <summary>
    /// Per device and model, what was earned after <paramref name="since"/>: a report that started earlier counts for the
    /// share of its period inside the window. Each row carries the account (the surviving one after a merge) and when
    /// that account was made, so the website can ask for computers of several established accounts.
    /// </summary>
    public IReadOnlyList<(string DeviceId, string Kind, string Model, double Seconds, double UserUsd, double ElectricityUsd, string AccountId, DateTimeOffset? AccountCreatedAt)>
        EarningsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT r.device_id, r.kind, r.model, r.period_start, r.period_end, r.seconds, r.user_usd, r.electricity_usd,
                   COALESCE(a.merged_into, r.account_id), a.created_at
            FROM earnings_reports r LEFT JOIN accounts a ON a.account_id = r.account_id
            WHERE r.period_end > $s AND r.model IS NOT NULL AND COALESCE(a.is_test, 0) = 0
            """;
        Bind(cmd, [("$s", Format(since))]);
        using var r = cmd.ExecuteReader();
        var rows = new List<(string Device, string Kind, string Model, double Share, double Seconds, double User, double Electricity, string Account, DateTimeOffset? Created)>();
        while (r.Read())
        {
            var (start, end) = (Parse(r.GetString(3)), Parse(r.GetString(4)));
            var period = (end - start).TotalSeconds;
            var inside = (end - (start > since ? start : since)).TotalSeconds;
            var share = period > 0 ? Math.Clamp(inside / period, 0, 1) : 1;
            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), share, r.GetDouble(5), r.GetDouble(6), r.GetDouble(7), r.GetString(8),
                r.IsDBNull(9) ? null : Parse(r.GetString(9))));
        }
        return rows
            .GroupBy(x => (x.Device, x.Kind, x.Model))
            .Select(g => (g.Key.Device, g.Key.Kind, g.Key.Model, g.Sum(x => x.Seconds * x.Share), g.Sum(x => x.User * x.Share),
                g.Sum(x => x.Electricity * x.Share), g.First().Account, g.First().Created))
            .ToList();
    }

    /// <summary>
    /// The processors and graphics cards computers have reported, ever, and how many computers each. Only computers that
    /// agreed to "Share analytics" and mined for a while appear.
    /// </summary>
    public IReadOnlyList<(string Kind, string Model, long Devices)> ReportedHardware()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT r.kind, r.model, COUNT(DISTINCT r.device_id) AS n
            FROM earnings_reports r LEFT JOIN accounts a ON a.account_id = r.account_id
            WHERE r.kind IN ('cpu', 'gpu') AND r.model IS NOT NULL AND COALESCE(a.is_test, 0) = 0
            GROUP BY r.kind, r.model ORDER BY r.kind, n DESC, r.model
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return list;
    }

    public IReadOnlyList<(string Kind, string? Model, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, double Seconds, double UserUsd, double ElectricityUsd)> EarningsReportsFor(string accountId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT kind, model, period_start, period_end, seconds, user_usd, electricity_usd FROM earnings_reports
            WHERE account_id = $a ORDER BY period_start, kind
            """;
        Bind(cmd, [("$a", accountId)]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string?, DateTimeOffset, DateTimeOffset, double, double, double)>();
        while (r.Read())
            list.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), Parse(r.GetString(2)), Parse(r.GetString(3)), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6)));
        return list;
    }

    /// <summary>Accounts paid at their own address (not merged or deleted), with the address as stored.</summary>
    public IReadOnlyList<(string AccountId, string Wallet)> OwnWallets()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT account_id, own_wallet FROM accounts WHERE own_wallet IS NOT NULL AND merged_into IS NULL AND deleted_at IS NULL";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    /// <param name="address">The payout address the pool was read for, in its canonical form ("USDT:T…").</param>
    public void SetPoolPayout(string accountId, string address, string coin, double paid, double paidUsd, double rewarded30dUsd, DateTimeOffset now) =>
        Execute("""
            INSERT INTO pool_payouts (account_id, address, coin, paid, paid_usd, rewarded_30d_usd, checked_at)
            VALUES ($a, $ad, $c, $p, $pu, $r, $t)
            ON CONFLICT(account_id) DO UPDATE SET address = $ad, coin = $c, paid = $p, paid_usd = $pu, rewarded_30d_usd = $r, checked_at = $t
            """, ("$a", accountId), ("$ad", address), ("$c", coin), ("$p", paid), ("$pu", paidUsd), ("$r", rewarded30dUsd), ("$t", Format(now)));

    /// <summary>The account's address no longer counts for the website (mined elsewhere too, or the pool can't show whose workers).</summary>
    public void DeletePoolPayout(string accountId) => Execute("DELETE FROM pool_payouts WHERE account_id = $a", ("$a", accountId));

    /// <summary>
    /// What the pools have paid Otium users' own addresses, in dollars at the time of each check, how many addresses were
    /// paid, and how many the pools have credited or paid at all. Each address counts once, however many accounts use it
    /// (its latest check), so sharing one address between accounts can't multiply the figures.
    /// </summary>
    public (double PaidUsd, double Rewarded30dUsd, long PaidAccounts, long EarningAccounts) PoolPayoutTotals()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            WITH latest AS (
                SELECT p.paid, p.paid_usd, p.rewarded_30d_usd,
                       ROW_NUMBER() OVER (PARTITION BY COALESCE(p.address, 'account:' || p.account_id) ORDER BY p.checked_at DESC) AS n
                FROM pool_payouts p JOIN accounts a ON a.account_id = p.account_id
                WHERE a.merged_into IS NULL AND a.deleted_at IS NULL AND a.is_test = 0
            )
            SELECT COALESCE(SUM(paid_usd), 0), COALESCE(SUM(rewarded_30d_usd), 0), COALESCE(SUM(CASE WHEN paid > 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN paid > 0 OR rewarded_30d_usd > 0 THEN 1 ELSE 0 END), 0)
            FROM latest WHERE n = 1
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetDouble(0), r.GetDouble(1), r.GetInt64(2), r.GetInt64(3));
    }

    // ---------- Otium's internet-sharing fee ----------

    public sealed record SharingFeePayment(long Id, string AccountId, long AmountMicro, DateTimeOffset CreatedAt, DateTimeOffset? SeenAt);

    /// <summary>A payout route with Otium's fee on it; the fee is owed once a transfer to <paramref name="deposit"/> shows up.</summary>
    public void AddSharingRoute(string accountId, string deposit, long feeMicro, DateTimeOffset now) =>
        Execute("INSERT INTO sharing_routes (account_id, deposit, fee_micro, created_at) VALUES ($a, $d, $f, $c)",
            ("$a", accountId), ("$d", deposit.ToLowerInvariant()), ("$f", feeMicro), ("$c", Format(now)));

    /// <summary>Deposit addresses of routes made since <paramref name="since"/> that nothing was paid into yet.</summary>
    public IReadOnlyList<string> UnusedSharingDeposits(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT deposit FROM sharing_routes WHERE used_at IS NULL AND created_at > $s";
        Bind(cmd, [("$s", Format(since))]);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
            list.Add(r.GetString(0));
        return list;
    }

    public void MarkSharingDepositUsed(string deposit, DateTimeOffset at) =>
        Execute("UPDATE sharing_routes SET used_at = $t WHERE deposit = $d AND used_at IS NULL", ("$d", deposit.ToLowerInvariant()), ("$t", Format(at)));

    /// <summary>Otium's fee on the account's payouts that went through, and what of it arrived at Otium's address.</summary>
    public (long Owed, long Paid) SharingFeeTotals(string accountId) =>
        (Scalar<long>("SELECT COALESCE(SUM(fee_micro), 0) FROM sharing_routes WHERE account_id = $a AND used_at IS NOT NULL", ("$a", accountId)),
         Scalar<long>("SELECT COALESCE(SUM(amount_micro), 0) FROM sharing_fee_payments WHERE account_id = $a AND seen_at IS NOT NULL", ("$a", accountId)));

    /// <summary>Fee payments the server asked this account for that haven't arrived, oldest first.</summary>
    public IReadOnlyList<SharingFeePayment> OpenSharingFeePayments(string accountId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, account_id, amount_micro, created_at FROM sharing_fee_payments WHERE account_id = $a AND seen_at IS NULL ORDER BY id";
        Bind(cmd, [("$a", accountId)]);
        using var r = cmd.ExecuteReader();
        var list = new List<SharingFeePayment>();
        while (r.Read())
            list.Add(new SharingFeePayment(r.GetInt64(0), r.GetString(1), r.GetInt64(2), Parse(r.GetString(3)), null));
        return list;
    }

    /// <summary>
    /// Records a fee payment the server asks the account for: <paramref name="baseMicro"/> moved by the smallest offset
    /// (+1, -1, +2, -2… microcredits, never 0, staying at or above <paramref name="minimumMicro"/>) that no other payment
    /// still on its way uses, so a transfer of exactly that amount can only be this one. Null if none is free.
    /// </summary>
    public SharingFeePayment? AddSharingFeePayment(string accountId, long baseMicro, long minimumMicro, int maxOffset, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        var taken = new HashSet<long>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT amount_micro FROM sharing_fee_payments WHERE seen_at IS NULL AND amount_micro BETWEEN $lo AND $hi";
            Bind(cmd, [("$lo", baseMicro - maxOffset), ("$hi", baseMicro + maxOffset)]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                taken.Add(r.GetInt64(0));
        }
        long? amount = null;
        for (var offset = 1; offset <= maxOffset && amount is null; offset++)
        {
            foreach (var candidate in new[] { baseMicro + offset, baseMicro - offset })
            {
                if (candidate >= minimumMicro && !taken.Contains(candidate))
                {
                    amount = candidate;
                    break;
                }
            }
        }
        if (amount is null)
            return null;
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO sharing_fee_payments (account_id, amount_micro, created_at) VALUES ($a, $m, $c); SELECT last_insert_rowid();";
            Bind(insert, [("$a", accountId), ("$m", amount.Value), ("$c", Format(now))]);
            var id = (long)insert.ExecuteScalar()!;
            tx.Commit();
            return new SharingFeePayment(id, accountId, amount.Value, now, null);
        }
    }

    /// <summary>
    /// A transfer of exactly <paramref name="amountMicro"/> reached Otium's address: marks the oldest payment of that
    /// amount still on its way as arrived. <paramref name="transfer"/> (transaction and log index) is kept so reading the
    /// same blocks again doesn't count it twice. Returns whether it matched a payment.
    /// </summary>
    public bool MatchSharingFeePayment(long amountMicro, string transfer, DateTimeOffset at)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var seen = connection.CreateCommand();
        seen.Transaction = tx;
        seen.CommandText = "SELECT COUNT(*) FROM sharing_fee_payments WHERE transfer = $t";
        Bind(seen, [("$t", transfer)]);
        if ((long)seen.ExecuteScalar()! > 0)
            return true;
        using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText = """
            UPDATE sharing_fee_payments SET seen_at = $at, transfer = $t
            WHERE id = (SELECT id FROM sharing_fee_payments WHERE amount_micro = $m AND seen_at IS NULL ORDER BY id LIMIT 1)
            """;
        Bind(update, [("$at", Format(at)), ("$t", transfer), ("$m", amountMicro)]);
        var matched = update.ExecuteNonQuery() > 0;
        tx.Commit();
        return matched;
    }

    /// <summary>How far a chain was read: the last block, and the time up to which nothing newer was missed.</summary>
    public (long Block, DateTimeOffset ThroughAt)? ChainScan(string name)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT block, through_at FROM chain_scans WHERE name = $n";
        Bind(cmd, [("$n", name)]);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), Parse(r.GetString(1))) : null;
    }

    public void SetChainScan(string name, long block, DateTimeOffset throughAt) =>
        Execute("""
            INSERT INTO chain_scans (name, block, through_at) VALUES ($n, $b, $t)
            ON CONFLICT(name) DO UPDATE SET block = $b, through_at = $t
            """, ("$n", name), ("$b", block), ("$t", Format(throughAt)));

    // ---------- profitability feed ----------

    /// <summary>The last good revenue the feed gave for a coin (USD per H/s per day, and the feed's own timestamp), or null.</summary>
    public (double UsdPerHashPerSecondDay, DateTimeOffset UpdatedAt)? FeedPrice(int coinId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT usd_per_hps, updated_at FROM feed_prices WHERE coin_id = $c";
        Bind(cmd, [("$c", coinId)]);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetDouble(0), Parse(r.GetString(1))) : null;
    }

    public void SetFeedPrice(int coinId, double usdPerHashPerSecondDay, DateTimeOffset updatedAt) =>
        Execute("""
            INSERT INTO feed_prices (coin_id, usd_per_hps, updated_at) VALUES ($c, $u, $t)
            ON CONFLICT(coin_id) DO UPDATE SET usd_per_hps = $u, updated_at = $t
            """, ("$c", coinId), ("$u", usdPerHashPerSecondDay), ("$t", Format(updatedAt)));

    // ---------- fee slices ----------

    /// <summary>A pool showed this computer's miner (the 8 hex digits after "ot" in its worker name) working at <paramref name="place"/>.</summary>
    public void RecordWorkerSighting(string worker, string place, DateTimeOffset now) =>
        Execute("""
            INSERT INTO worker_sightings (worker, place, first_seen, last_seen) VALUES ($w, $p, $t, $t)
            ON CONFLICT(worker, place) DO UPDATE SET last_seen = $t
            """, ("$w", worker), ("$p", place), ("$t", Format(now)));

    public void DeleteWorkerSightingsBefore(DateTimeOffset before) =>
        Execute("DELETE FROM worker_sightings WHERE last_seen < $b", ("$b", Format(before)));

    /// <summary>
    /// A computer's fee slice is the last ~29 minutes of each 24 hours of its mining time (<c>FeePolicy.CycleLength</c>:
    /// the user's share comes first), so one that has mined less than a day hasn't reached it yet. The gap check waits for
    /// this much per processor or graphics card before it counts a missing slice (a day, and a little over for the slice).
    /// </summary>
    public static readonly TimeSpan FeeSliceReachedAfter = TimeSpan.FromHours(26);

    /// <summary>
    /// Computers the pools showed mining on their own address within <paramref name="window"/> (and first at least
    /// <paramref name="settle"/> ago), without one sighting on Otium's fee address in that window, whose account had no
    /// fee-free time in it, and whose processor or graphics card has mined at least <see cref="FeeSliceReachedAfter"/>
    /// (earlier, the slice isn't due yet): they mine without Otium's fee.
    /// </summary>
    public IReadOnlyList<(string DeviceId, string AccountId, DateTimeOffset MiningSeen, DateTimeOffset? FeeSeen)> FeeSliceGaps(
        DateTimeOffset now, TimeSpan window, TimeSpan settle)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.device_id, a.account_id, own.last_seen, fee.last_seen
            FROM worker_sightings own
            JOIN devices d ON substr(d.device_id, 1, 8) = own.worker
            JOIN accounts a ON a.account_id = d.account_id
            LEFT JOIN worker_sightings fee ON fee.worker = own.worker AND fee.place = 'fee'
            WHERE own.place = 'own' AND own.last_seen >= $since AND own.first_seen <= $settled
              AND (fee.last_seen IS NULL OR fee.last_seen < $since)
              AND (a.fee_free_until IS NULL OR a.fee_free_until < $since)
              AND (d.cpu_mined_seconds >= $due OR d.gpu_mined_seconds >= $due)
              AND a.merged_into IS NULL AND a.deleted_at IS NULL
            ORDER BY own.last_seen DESC
            """;
        cmd.Parameters.AddWithValue("$due", FeeSliceReachedAfter.TotalSeconds);
        cmd.Parameters.AddWithValue("$since", Format(now - window));
        cmd.Parameters.AddWithValue("$settled", Format(now - settle));
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, DateTimeOffset, DateTimeOffset?)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2), System.Globalization.CultureInfo.InvariantCulture),
                r.IsDBNull(3) ? null : DateTimeOffset.Parse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture)));
        return list;
    }

    // ---------- ledger ----------

    public void AddLedger(string accountId, string kind, long micros, DateTimeOffset now, DateTimeOffset availableAt, string? reference) =>
        Execute("INSERT INTO ledger (account_id, kind, micros, created_at, available_at, reference) VALUES ($d, $k, $m, $c, $a, $r)",
            ("$d", accountId), ("$k", kind), ("$m", micros), ("$c", Format(now)), ("$a", Format(availableAt)), ("$r", reference));

    public IReadOnlyList<LedgerEntry> LedgerFor(string accountId) =>
        QueryLedger("SELECT * FROM ledger WHERE account_id = $p ORDER BY id", ("$p", accountId));

    public BalanceTotals Balance(string accountId, DateTimeOffset now)
    {
        var entries = QueryLedger("SELECT * FROM ledger WHERE account_id = $p", ("$p", accountId));
        long available = 0, pending = 0, lifetime = 0, referral = 0;
        foreach (var e in entries)
        {
            if (e.AvailableAt <= now)
                available += e.Micros;
            else
                pending += e.Micros;
            if (e.Kind is LedgerKinds.Earning or LedgerKinds.Referral)
                lifetime += e.Micros;
            if (e.Kind == LedgerKinds.Referral)
                referral += e.Micros;
        }
        return new BalanceTotals(available, pending, lifetime, referral);
    }

    /// <summary>Earnings credited to users for a source, identified by its ledger reference prefix (e.g. "kx:").</summary>
    public long CreditedWithReferencePrefix(string prefix) =>
        Scalar<long>("SELECT COALESCE(SUM(micros), 0) FROM ledger WHERE kind = 'earning' AND reference LIKE $p", ("$p", prefix + "%"));

    /// <summary>Gross earnings credited to an account (before any cash-outs), for referral verification.</summary>
    public long LifetimeEarningMicros(string accountId) =>
        Scalar<long>("SELECT COALESCE(SUM(micros), 0) FROM ledger WHERE account_id = $d AND kind = 'earning'", ("$d", accountId));

    /// <summary>
    /// Debits the whole available balance and records the cash-out in one transaction, so a double-click or
    /// two computers can never spend the same money twice. Returns null when the available balance is below the minimum.
    /// </summary>
    public CashoutRecord? DebitAndCreateCashout(string accountId, string method, string destination, long minimumMicros, string status, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);

        long available;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COALESCE(SUM(micros), 0) FROM ledger WHERE account_id = $d AND available_at <= $now";
            cmd.Parameters.AddWithValue("$d", accountId);
            cmd.Parameters.AddWithValue("$now", Format(now));
            available = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (available < minimumMicros || available <= 0)
        {
            tx.Rollback();
            return null;
        }

        var cashout = new CashoutRecord($"co_{Guid.NewGuid():N}", accountId, method, destination, available, status, now, now, null, null, 0);
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO cashouts (id, account_id, method, destination, micros, status, created_at, updated_at, attempts)
                VALUES ($id, $d, $m, $dest, $micros, $s, $c, $c, 0);
                INSERT INTO ledger (account_id, kind, micros, created_at, available_at, reference)
                VALUES ($d, 'cashout', -$micros, $c, $c, $id);
                """;
            cmd.Parameters.AddWithValue("$id", cashout.Id);
            cmd.Parameters.AddWithValue("$d", accountId);
            cmd.Parameters.AddWithValue("$m", method);
            cmd.Parameters.AddWithValue("$dest", destination);
            cmd.Parameters.AddWithValue("$micros", available);
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$c", Format(now));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return cashout;
    }

    // ---------- cash-outs ----------

    public CashoutRecord? FindCashout(string id) => QueryCashouts("SELECT * FROM cashouts WHERE id = $p", ("$p", id)).FirstOrDefault();

    public IReadOnlyList<CashoutRecord> CashoutsFor(string accountId, int limit = 10) =>
        QueryCashouts($"SELECT * FROM cashouts WHERE account_id = $p ORDER BY created_at DESC LIMIT {limit}", ("$p", accountId));

    public IReadOnlyList<CashoutRecord> CashoutsWithStatus(params string[] statuses) =>
        QueryCashouts($"SELECT * FROM cashouts WHERE status IN ({string.Join(",", statuses.Select((_, i) => $"$s{i}"))}) ORDER BY created_at",
            statuses.Select((s, i) => ($"$s{i}", (object?)s)).ToArray());

    /// <summary>Cash-outs debited from balances but not paid yet.</summary>
    public long OpenCashoutMicros() =>
        Scalar<long>("SELECT COALESCE(SUM(micros), 0) FROM cashouts WHERE status IN ('queued','review','sending')");

    /// <summary>Everything ever paid out to an account.</summary>
    public long PaidOutMicros(string accountId) =>
        Scalar<long>("SELECT COALESCE(SUM(micros), 0) FROM cashouts WHERE account_id = $d AND status = 'paid'", ("$d", accountId));

    public bool HasOpenCashout(string accountId) =>
        Scalar<long>("SELECT COUNT(*) FROM cashouts WHERE account_id = $d AND status IN ('queued','review','sending')", ("$d", accountId)) > 0;

    /// <summary>Other accounts that have cashed out to the same destination (a sign of one person running many accounts).</summary>
    public long OtherAccountsUsingDestination(string destination, string accountId) =>
        Scalar<long>("SELECT COUNT(DISTINCT account_id) FROM cashouts WHERE destination = $dest AND account_id <> $d", ("$dest", destination), ("$d", accountId));

    public long AutoPaidMicrosSince(DateTimeOffset since) =>
        Scalar<long>("SELECT COALESCE(SUM(micros), 0) FROM cashouts WHERE status IN ('queued','sending','paid') AND note IS NULL AND created_at >= $s", ("$s", Format(since)));

    public void UpdateCashout(string id, string status, DateTimeOffset now, string? providerReference = null, string? note = null, bool countAttempt = false) =>
        Execute("""
            UPDATE cashouts SET status = $s, updated_at = $u,
                provider_reference = COALESCE($ref, provider_reference),
                note = COALESCE($note, note),
                attempts = attempts + $inc
            WHERE id = $id
            """,
            ("$s", status), ("$u", Format(now)), ("$ref", providerReference), ("$note", note), ("$inc", countAttempt ? 1 : 0), ("$id", id));

    /// <summary>Marks a cash-out failed and returns its amount to the balance (immediately available).</summary>
    public void FailAndRefund(CashoutRecord cashout, string reason, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE cashouts SET status = 'failed', updated_at = $u, note = $note WHERE id = $id AND status <> 'failed';
            INSERT INTO ledger (account_id, kind, micros, created_at, available_at, reference)
            SELECT account_id, 'refund', micros, $u, $u, id FROM cashouts WHERE id = $id AND changes() > 0;
            """;
        cmd.Parameters.AddWithValue("$u", Format(now));
        cmd.Parameters.AddWithValue("$note", reason);
        cmd.Parameters.AddWithValue("$id", cashout.Id);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // ---------- crediting progress ----------

    /// <summary>Timestamp (Unix ms) of the last pool hashrate point already credited, per worker.</summary>
    public IReadOnlyDictionary<string, long> WorkerProgress()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT worker_id, last_ts_ms FROM worker_progress";
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
            result[reader.GetString(0)] = reader.GetInt64(1);
        return result;
    }

    public void SetWorkerProgress(string workerId, long lastTsMs, DateTimeOffset now) =>
        Execute("""
            INSERT INTO worker_progress (worker_id, last_ts_ms, updated_at) VALUES ($w, $t, $u)
            ON CONFLICT(worker_id) DO UPDATE SET last_ts_ms = excluded.last_ts_ms, updated_at = excluded.updated_at
            """, ("$w", workerId), ("$t", lastTsMs), ("$u", Format(now)));

    // ---------- pool addresses (sharding) ----------

    public void AddPoolWallet(string address, DateTimeOffset now) =>
        Execute("INSERT OR IGNORE INTO pool_wallets (address, created_at) VALUES ($a, $c)", ("$a", address), ("$c", Format(now)));

    /// <summary>Pool addresses with how many balance accounts each one carries, least loaded first.</summary>
    // ---------- Mysterium sponsorships ----------

    public void AddMystSponsorship(MystSponsorshipRecord r) =>
        Execute("""
            INSERT INTO myst_sponsorships (identity, channel, account_id, device_id, ip, amount_micro, tx, created_at)
            VALUES ($i, $c, $a, $d, $ip, $m, $t, $at)
            """, ("$i", r.Identity), ("$c", r.ChannelAddress), ("$a", r.AccountId), ("$d", r.DeviceId), ("$ip", r.Ip),
            ("$m", (long)decimal.Round(r.AmountMyst * 1_000_000m)), ("$t", r.TransactionId), ("$at", Format(r.CreatedAt)));

    public MystSponsorshipRecord? FindMystSponsorship(string identity)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT identity, channel, account_id, device_id, ip, amount_micro, tx, created_at FROM myst_sponsorships WHERE identity = $i";
        cmd.Parameters.AddWithValue("$i", identity);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? new MystSponsorshipRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt64(5) / 1_000_000m, reader.GetString(6), Parse(reader.GetString(7)))
            : null;
    }

    public long MystSponsorshipsForDevice(string deviceId) =>
        Scalar<long>("SELECT COUNT(*) FROM myst_sponsorships WHERE device_id = $d", ("$d", deviceId));

    public long MystSponsorshipsForAccount(string accountId) =>
        Scalar<long>("SELECT COUNT(*) FROM myst_sponsorships WHERE account_id = $a", ("$a", accountId));

    public long MystSponsorshipsFromIpSince(string ip, DateTimeOffset since) =>
        Scalar<long>("SELECT COUNT(*) FROM myst_sponsorships WHERE ip = $ip AND created_at >= $s", ("$ip", ip), ("$s", Format(since)));

    /// <summary>MYST paid out in registration fees since <paramref name="since"/> (or ever).</summary>
    public decimal MystSponsoredSince(DateTimeOffset? since = null) =>
        Scalar<long>("SELECT COALESCE(SUM(amount_micro), 0) FROM myst_sponsorships WHERE created_at >= $s",
            ("$s", Format(since ?? DateTimeOffset.MinValue))) / 1_000_000m;

    public long MystSponsorshipCount() => Scalar<long>("SELECT COUNT(*) FROM myst_sponsorships");

    /// <summary>
    /// Live accounts by payout coin: the part before ":" of the payout target, "XMR" for a bare Monero address, and
    /// "none" for accounts without one yet. For the non-custodial admin dashboard.
    /// </summary>
    public IReadOnlyList<(string Coin, long Accounts)> PayoutCoinCounts()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN own_wallet IS NULL THEN 'none'
                        WHEN instr(own_wallet, ':') > 0 THEN substr(own_wallet, 1, instr(own_wallet, ':') - 1)
                        ELSE 'XMR' END AS coin,
                   COUNT(*) AS n
            FROM accounts WHERE merged_into IS NULL AND deleted_at IS NULL AND is_test = 0
            GROUP BY coin ORDER BY n DESC, coin
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, long)>();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetInt64(1)));
        return result;
    }

    /// <summary>Accounts that joined through an invite, and how many of them have been verified by their pool.</summary>
    public (long Referred, long Verified) ReferralCounts() => (
        Scalar<long>("SELECT COUNT(*) FROM accounts WHERE referred_by IS NOT NULL AND merged_into IS NULL AND is_test = 0"),
        Scalar<long>("SELECT COUNT(*) FROM accounts WHERE referred_by IS NOT NULL AND verified = 1 AND merged_into IS NULL AND is_test = 0"));

    public long DevicesSeenSince(DateTimeOffset since) =>
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE last_seen_at >= $s AND {NotTest}", ("$s", Format(since)));

    /// <summary>Live accounts (not merged or deleted), and how many of them were created after <paramref name="since"/>.</summary>
    public (long Total, long New) AccountCounts(DateTimeOffset since) => (
        Scalar<long>("SELECT COUNT(*) FROM accounts WHERE merged_into IS NULL AND deleted_at IS NULL AND is_test = 0"),
        Scalar<long>("SELECT COUNT(*) FROM accounts WHERE merged_into IS NULL AND deleted_at IS NULL AND is_test = 0 AND created_at >= $s", ("$s", Format(since))));

    public long DeviceCount() => Scalar<long>($"SELECT COUNT(*) FROM devices WHERE {NotTest}");

    /// <summary>Leaves out computers of the operator's test accounts (for queries over <c>devices</c>).</summary>
    private const string NotTest = "account_id NOT IN (SELECT account_id FROM accounts WHERE is_test = 1)";

    /// <summary>Accounts with at least one computer seen since <paramref name="since"/>.</summary>
    public long AccountsSeenSince(DateTimeOffset since) =>
        Scalar<long>($"SELECT COUNT(DISTINCT account_id) FROM devices WHERE last_seen_at >= $s AND {NotTest}", ("$s", Format(since)));

    /// <summary>Computers whose processor, graphics card, or either reported mining since <paramref name="since"/>.</summary>
    public (long Cpu, long Gpu, long Any) DevicesMiningSince(DateTimeOffset since) => (
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE cpu_mined_at >= $s AND {NotTest}", ("$s", Format(since))),
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE gpu_mined_at >= $s AND {NotTest}", ("$s", Format(since))),
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE (cpu_mined_at >= $s OR gpu_mined_at >= $s) AND {NotTest}", ("$s", Format(since))));

    /// <summary>Computers that joined before <paramref name="joinedBefore"/>, and how many of them were seen since <paramref name="seenSince"/>.</summary>
    public (long Joined, long StillSeen) Retention(DateTimeOffset joinedBefore, DateTimeOffset seenSince) => (
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE created_at < $j AND {NotTest}", ("$j", Format(joinedBefore))),
        Scalar<long>($"SELECT COUNT(*) FROM devices WHERE created_at < $j AND last_seen_at >= $s AND {NotTest}", ("$j", Format(joinedBefore)), ("$s", Format(seenSince))));

    /// <summary>Records what the computer's processor and graphics card are doing (tags already checked against the list).</summary>
    public void SetEngineStates(string deviceId, string cpuState, string gpuState, string? cpuReason = null, string? gpuReason = null) =>
        Execute("UPDATE devices SET cpu_state = $c, gpu_state = $g, cpu_reason = $cr, gpu_reason = $gr WHERE device_id = $d",
            ("$c", cpuState), ("$g", gpuState), ("$cr", cpuReason), ("$gr", gpuReason), ("$d", deviceId));

    /// <summary>
    /// The reasons computers seen since <paramref name="since"/> gave for an "error…" state, with how many gave each, most
    /// common first, for the processor ("cpu") and the graphics card ("gpu").
    /// </summary>
    public IReadOnlyList<(string Device, string Reason, long Computers)> EngineProblemsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"SELECT 'cpu', cpu_reason, COUNT(*) FROM devices WHERE last_seen_at >= $s AND cpu_reason IS NOT NULL AND {NotTest} GROUP BY cpu_reason " +
            "UNION ALL " +
            $"SELECT 'gpu', gpu_reason, COUNT(*) FROM devices WHERE last_seen_at >= $s AND gpu_reason IS NOT NULL AND {NotTest} GROUP BY gpu_reason " +
            "ORDER BY 1, 3 DESC";
        Bind(cmd, [("$s", Format(since))]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>
    /// How many computers seen since <paramref name="since"/> were in each state at their last check-in, for the processor
    /// ("cpu") and the graphics card ("gpu"); computers whose app doesn't report states (before 0.1.3) are left out.
    /// </summary>
    public IReadOnlyList<(string Device, string State, long Computers)> EngineStatesSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"SELECT 'cpu', cpu_state, COUNT(*) FROM devices WHERE last_seen_at >= $s AND cpu_state IS NOT NULL AND {NotTest} GROUP BY cpu_state " +
            "UNION ALL " +
            $"SELECT 'gpu', gpu_state, COUNT(*) FROM devices WHERE last_seen_at >= $s AND gpu_state IS NOT NULL AND {NotTest} GROUP BY gpu_state " +
            "ORDER BY 1, 3 DESC";
        Bind(cmd, [("$s", Format(since))]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>App versions of the computers seen since <paramref name="since"/>, most used first (null: too old to say).</summary>
    public IReadOnlyList<(string? Version, long Devices)> AppVersionsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT app_version, COUNT(*) AS n FROM devices WHERE last_seen_at >= $s AND {NotTest} GROUP BY app_version ORDER BY n DESC, app_version DESC";
        Bind(cmd, [("$s", Format(since))]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string?, long)>();
        while (r.Read())
            list.Add((r.IsDBNull(0) ? null : r.GetString(0), r.GetInt64(1)));
        return list;
    }

    /// <summary>One live account for the admin dashboard's list: no email address or secrets, the payout address shortened.</summary>
    public sealed record AdminAccountRow(
        string AccountId, DateTimeOffset CreatedAt, string? Payout, bool HasEmail, bool Invited, bool Verified, bool IsTest,
        long Computers, DateTimeOffset? LastSeen, DateTimeOffset? LastMined, double CpuHours, double GpuHours, string? AppVersion);

    /// <summary>Live accounts (not merged or deleted), newest first, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<AdminAccountRow> AdminAccounts(int limit)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT a.account_id, a.created_at, a.own_wallet, a.email IS NOT NULL, a.referred_by IS NOT NULL, a.verified, a.is_test,
                   COUNT(d.device_id), MAX(d.last_seen_at), MAX(MAX(COALESCE(d.cpu_mined_at, '')), MAX(COALESCE(d.gpu_mined_at, ''))),
                   COALESCE(SUM(d.cpu_mined_seconds), 0), COALESCE(SUM(d.gpu_mined_seconds), 0),
                   (SELECT v.app_version FROM devices v WHERE v.account_id = a.account_id AND v.app_version IS NOT NULL ORDER BY v.last_seen_at DESC LIMIT 1)
            FROM accounts a LEFT JOIN devices d ON d.account_id = a.account_id
            WHERE a.merged_into IS NULL AND a.deleted_at IS NULL
            GROUP BY a.account_id
            ORDER BY a.created_at DESC
            LIMIT $n
            """;
        Bind(cmd, [("$n", limit)]);
        using var r = cmd.ExecuteReader();
        var list = new List<AdminAccountRow>();
        while (r.Read())
        {
            list.Add(new AdminAccountRow(
                r.GetString(0), Parse(r.GetString(1)), ShortPayout(r.IsDBNull(2) ? null : r.GetString(2)), r.GetInt64(3) == 1, r.GetInt64(4) == 1,
                !r.IsDBNull(5) && r.GetInt64(5) == 1, r.GetInt64(6) == 1, r.GetInt64(7), r.IsDBNull(8) ? null : Parse(r.GetString(8)),
                r.IsDBNull(9) || r.GetString(9).Length == 0 ? null : Parse(r.GetString(9)),
                Math.Round(r.GetDouble(10) / 3600, 1), Math.Round(r.GetDouble(11) / 3600, 1), r.IsDBNull(12) ? null : r.GetString(12)));
        }
        return list;
    }

    /// <summary>"USDT:TB2xNF…c9Qp": the coin and enough of the address to tell accounts apart.</summary>
    internal static string? ShortPayout(string? wallet)
    {
        if (string.IsNullOrEmpty(wallet))
            return null;
        var colon = wallet.IndexOf(':');
        var (coin, address) = colon > 0 ? (wallet[..colon], wallet[(colon + 1)..]) : ("XMR", wallet);
        return address.Length <= 12 ? $"{coin}:{address}" : $"{coin}:{address[..6]}…{address[^4..]}";
    }

    /// <summary>Marks a live account as one of the operator's tests (left out of every count), or not. False if there's no such account.</summary>
    public bool SetTestAccount(string accountId, bool isTest) =>
        Execute("UPDATE accounts SET is_test = $t WHERE account_id = $a AND merged_into IS NULL AND deleted_at IS NULL",
            ("$t", isTest ? 1 : 0), ("$a", accountId)) > 0;

    /// <summary>Live accounts marked as tests.</summary>
    public long TestAccountCount() =>
        Scalar<long>("SELECT COUNT(*) FROM accounts WHERE is_test = 1 AND merged_into IS NULL AND deleted_at IS NULL");

    public sealed record DayActivity(DateOnly Day, long Devices, long Accounts, long CpuMining, long GpuMining, long NewDevices, long NewAccounts);

    /// <summary>
    /// Each of the last <paramref name="days"/> UTC days, oldest first: active computers and accounts, computers whose
    /// processor or graphics card mined, and new computers and accounts. Days before the server counted show zeros.
    /// </summary>
    public IReadOnlyList<DayActivity> DailyActivity(DateTimeOffset now, int days)
    {
        var first = DateOnly.FromDateTime(now.UtcDateTime).AddDays(1 - days);
        var from = Format(new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        using var connection = Open();
        var active = new Dictionary<string, (long, long, long, long)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT day, devices, accounts, cpu_mining, gpu_mining FROM daily_activity WHERE day >= $d";
            Bind(cmd, [("$d", first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                active[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
        }
        Dictionary<string, long> NewPerDay(string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            Bind(cmd, [("$s", from)]);
            using var r = cmd.ExecuteReader();
            var counts = new Dictionary<string, long>();
            while (r.Read())
                counts[r.GetString(0)] = r.GetInt64(1);
            return counts;
        }
        var newDevices = NewPerDay($"SELECT substr(created_at, 1, 10) AS day, COUNT(*) FROM devices WHERE created_at >= $s AND {NotTest} GROUP BY day");
        var newAccounts = NewPerDay("SELECT substr(created_at, 1, 10) AS day, COUNT(*) FROM accounts WHERE created_at >= $s AND merged_into IS NULL AND deleted_at IS NULL AND is_test = 0 GROUP BY day");
        return Enumerable.Range(0, days).Select(i =>
        {
            var day = first.AddDays(i);
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (devices, accounts, cpu, gpu) = active.GetValueOrDefault(key);
            return new DayActivity(day, devices, accounts, cpu, gpu, newDevices.GetValueOrDefault(key), newAccounts.GetValueOrDefault(key));
        }).ToList();
    }

    /// <summary>
    /// Computers registered on each of the last <paramref name="days"/> days (UTC), oldest first, including days with none.
    /// Timestamps are stored as round-trip strings, so the first ten characters are the UTC date.
    /// </summary>
    public IReadOnlyList<(DateOnly Day, long Devices)> NewDevicesPerDay(DateTimeOffset now, int days)
    {
        var first = DateOnly.FromDateTime(now.UtcDateTime).AddDays(1 - days);
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT substr(created_at, 1, 10) AS day, COUNT(*) FROM devices WHERE created_at >= $s AND {NotTest} GROUP BY day";
        Bind(cmd, [("$s", Format(new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)))]);
        using var r = cmd.ExecuteReader();
        var counts = new Dictionary<string, long>();
        while (r.Read())
            counts[r.GetString(0)] = r.GetInt64(1);
        return Enumerable.Range(0, days)
            .Select(i => first.AddDays(i))
            .Select(d => (d, counts.GetValueOrDefault(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))))
            .ToList();
    }

    public IReadOnlyList<(string Address, long Accounts)> PoolWalletLoads()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT w.address, (SELECT COUNT(*) FROM accounts a WHERE a.pool_wallet = w.address AND a.merged_into IS NULL) AS n
            FROM pool_wallets w ORDER BY n, w.created_at
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, long)>();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetInt64(1)));
        return result;
    }

    // ---------- tax tracking ----------

    public long PaidMicrosInYear(string accountId, int year) =>
        Scalar<long>("SELECT COALESCE(SUM(micros),0) FROM cashouts WHERE account_id = $d AND status IN ('queued','sending','paid') AND substr(created_at,1,4) = $y",
            ("$d", accountId), ("$y", year.ToString(CultureInfo.InvariantCulture)));

    // ---------- reporting ----------

    public (long Credited, long Referral, long Paid, long Liability) Totals(DateTimeOffset now) => (
        Scalar<long>("SELECT COALESCE(SUM(micros),0) FROM ledger WHERE kind = 'earning'"),
        Scalar<long>("SELECT COALESCE(SUM(micros),0) FROM ledger WHERE kind = 'referral'"),
        Scalar<long>("SELECT COALESCE(SUM(micros),0) FROM cashouts WHERE status = 'paid'"),
        Scalar<long>("SELECT COALESCE(SUM(micros),0) FROM ledger"));

    // ---------- plumbing ----------

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    /// <returns>The number of rows changed.</returns>
    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        return cmd.ExecuteNonQuery();
    }

    private T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static void Bind(SqliteCommand cmd, (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private AccountRecord? QueryAccount(string sql, string parameter) => QueryAccounts(sql, ("$p", parameter)).FirstOrDefault();

    private IReadOnlyList<AccountRecord> QueryAccounts(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<AccountRecord>();
        while (r.Read())
        {
            list.Add(new AccountRecord(
                r.GetString(r.GetOrdinal("account_id")),
                r.GetString(r.GetOrdinal("worker_id")),
                NullableString(r, "pool_wallet"),
                NullableString(r, "own_wallet"),
                r.GetString(r.GetOrdinal("code")),
                NullableString(r, "email"),
                NullableString(r, "referred_by"),
                ParseNullable(NullableString(r, "referred_at")),
                ParseNullable(NullableString(r, "fee_free_until")),
                r.GetInt64(r.GetOrdinal("verified")) != 0,
                ParseNullable(NullableString(r, "last_checked_at")),
                NullableString(r, "merged_into"),
                Parse(r.GetString(r.GetOrdinal("created_at"))),
                ParseNullable(NullableString(r, "deleted_at"))));
        }
        return list;
    }

    private IReadOnlyList<LedgerEntry> QueryLedger(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<LedgerEntry>();
        while (r.Read())
        {
            list.Add(new LedgerEntry(
                r.GetInt64(r.GetOrdinal("id")),
                r.GetString(r.GetOrdinal("account_id")),
                r.GetString(r.GetOrdinal("kind")),
                r.GetInt64(r.GetOrdinal("micros")),
                Parse(r.GetString(r.GetOrdinal("created_at"))),
                Parse(r.GetString(r.GetOrdinal("available_at"))),
                NullableString(r, "reference")));
        }
        return list;
    }

    private IReadOnlyList<CashoutRecord> QueryCashouts(string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<CashoutRecord>();
        while (r.Read())
        {
            list.Add(new CashoutRecord(
                r.GetString(r.GetOrdinal("id")),
                r.GetString(r.GetOrdinal("account_id")),
                r.GetString(r.GetOrdinal("method")),
                r.GetString(r.GetOrdinal("destination")),
                r.GetInt64(r.GetOrdinal("micros")),
                r.GetString(r.GetOrdinal("status")),
                Parse(r.GetString(r.GetOrdinal("created_at"))),
                Parse(r.GetString(r.GetOrdinal("updated_at"))),
                NullableString(r, "provider_reference"),
                NullableString(r, "note"),
                (int)r.GetInt64(r.GetOrdinal("attempts"))));
        }
        return list;
    }

    private static string? NullableString(SqliteDataReader r, string column)
    {
        var ordinal = r.GetOrdinal(column);
        return r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
    }

    // Fixed-width UTC timestamps sort correctly as text, which the SQL comparisons above rely on.
    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static object Format(DateTimeOffset? value) => value is { } v ? Format(v) : DBNull.Value;

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static DateTimeOffset? ParseNullable(string? value) => value is null ? null : Parse(value);
}
