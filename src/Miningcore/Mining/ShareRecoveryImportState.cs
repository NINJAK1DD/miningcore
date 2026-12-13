using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Miningcore.Mining;

/// <summary>
/// Durable, path-scoped state for the interval between recovery-source validation and source
/// retirement. Its presence blocks normal mining/appends so an imported journal cannot grow and
/// acquire a new whole-file hash before the committed source is archived.
/// </summary>
internal sealed class ShareRecoveryImportState
{
    public ShareRecoveryImportState(string recoveryFilename, string stateDirectory)
    {
        RecoveryFilename = Path.GetFullPath(recoveryFilename);
        var pathHash = ShareRecoveryFatalState.ComputeRecoveryPathHash(RecoveryFilename);
        Filename = Path.Combine(Path.GetFullPath(stateDirectory),
            "share-recovery-import", pathHash + ".import");
    }

    public string RecoveryFilename { get; }
    public string Filename { get; }
    internal Action<string> DirectorySync { get; set; } =
        ShareRecoveryFatalState.SyncDirectoryWhereSupported;
    internal Func<string, IEnumerable<string>> EnumerateEntries { get; set; } =
        Directory.EnumerateFileSystemEntries;
    internal Action<ImportPhase> WriteCheckpoint { get; set; } = _ => { };
    internal Action RemoveCheckpoint { get; set; } = () => { };
    internal Action RemoveDirectorySyncCheckpoint { get; set; } = () => { };

    internal void EnsureDirectoryDurable()
    {
        DurableDirectory.EnsureCreated(Path.GetDirectoryName(Filename)!,
            DirectorySync);
    }

    public ImportMarker TryRead()
    {
        EnsureDirectoryDurable();
        using var stream = RecoveryStateFile.TryOpenExactEntry(Filename,
            EnumerateEntries);
        return stream == null ? null : Read(stream);
    }

    public void EnsureNoOutstandingImport()
    {
        var marker = TryRead();
        if(marker == null)
            return;

        throw new InvalidDataException(
            $"Recovery source {RecoveryFilename} has an unfinished {marker.Phase.ToString().ToLowerInvariant()} " +
            $"import-retirement operation recorded at {Filename}. Resume recovery with the same " +
            "source and configuration; refusing normal startup or journal append until the " +
            "committed source is durably retired." +
            (marker.Ledger == null ? " Finish this unscoped import on its original version and database before upgrading; do not delete the marker." : ""));
    }

    public void EnsureCurrent(ImportMarker expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var current = TryRead();
        if(current == null || current != expected)
            throw new InvalidDataException(
                $"Recovery-import marker {Filename} changed during source retirement. " +
                "Preserve the source, archive and marker for reconciliation.");
    }

    public ImportMarker Begin(string fileHash, int recordCount,
        string archiveFilename, long? terminalSequence = null,
        string terminalDigest = null, bool terminalAnchorRequired = false, string ledger = null, string origins = null,bool preview=false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileHash);
        if(ledger != null && !ValidLedger(ledger))
            throw new InvalidDataException("Invalid recovery ledger identity");
        if(origins != null && (!RecoveryJournalOrigins.ValidBinding(origins) || ledger == null || !(IsLiveSocketLedger(ledger) || IsLiveTcpLedger(ledger))))
            throw new InvalidDataException("Invalid recovery origin binding");
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveFilename);
        if(recordCount < 0)
            throw new ArgumentOutOfRangeException(nameof(recordCount));

        var existing = TryRead();
        if(existing != null)
        {
            if(preview) throw new InvalidDataException("A recovery marker appeared during inspection; retry");
            if(!string.Equals(existing.FileHash, fileHash,
                   StringComparison.OrdinalIgnoreCase) ||
               existing.RecordCount != recordCount || existing.Ledger != ledger || existing.Origins != origins)
                throw new InvalidDataException(
                    $"Recovery import marker {Filename} identifies different source content. " +
                    "Preserve the source and marker for reconciliation.");

            return existing;
        }

        ValidateTerminalState(terminalSequence, terminalDigest,
            terminalAnchorRequired);
        var marker = new ImportMarker(ImportPhase.Pending,
            fileHash.ToUpperInvariant(), recordCount,
            Path.GetFullPath(archiveFilename), terminalSequence,
            terminalDigest?.ToUpperInvariant(), terminalAnchorRequired, ledger, Origins:origins);
        if(preview) return marker;
        try
        {
            Write(marker, false);
            return marker;
        }
        catch(IOException writeError)
        {
            existing = TryRead();
            if(existing == null)
                ExceptionDispatchInfo.Capture(writeError).Throw();

            if(!string.Equals(existing.FileHash, fileHash,
                   StringComparison.OrdinalIgnoreCase) ||
               existing.RecordCount != recordCount || existing.Ledger != ledger || existing.Origins != origins)
                throw new InvalidDataException(
                    $"Recovery import marker {Filename} was concurrently created for different " +
                    "source content. Preserve the source and marker for reconciliation.");

            return existing;
        }
    }

    public ImportMarker MarkCommitted(ImportMarker marker)
    {
        return Advance(marker, ImportPhase.Committed);
    }

    internal void Rebind(ImportMarker marker,string destination,string evidence,string confirmation,string origins=null)
    {
        EnsureCurrent(marker);
        // Append-only intent first: even a crash before atomic marker replacement
        // leaves both identities and the operator's attestation available for audit.
        var audit=Filename+".rebind-"+Guid.NewGuid().ToString("N");
        using(var stream=new FileStream(audit,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes($"recovery-rebind-v1\nutc={DateTime.UtcNow:O}\nphase={marker.Phase}\nfileHash={marker.FileHash}\nrecords={marker.RecordCount}\nold={marker.Ledger}\nnew={destination}\nevidence={evidence}\nconfirmation={confirmation}\n"));
            stream.Flush(true);
            if(origins != null)
            {
                stream.Write(Encoding.UTF8.GetBytes($"oldOrigins={marker.Origins}\nnewOrigins={origins}\n"));
                stream.Flush(true);
            }
        }
        DirectorySync(Path.GetDirectoryName(Filename)!);
        EnsureCurrent(marker);
        Write(marker with {Ledger=destination, Origins=origins, RequireManifest=marker.RequireManifest || evidence=="manifest-present"},true);
    }

    public ImportMarker RecordTerminalState(ImportMarker marker,
        long sequence, string digest, bool anchorRequired)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ValidateTerminalState(sequence, digest, anchorRequired);

        if(marker.TerminalSequence.HasValue)
        {
            EnsureTerminalStateMatches(marker, sequence, digest,
                anchorRequired);
            return marker;
        }

        var updated = marker with
        {
            TerminalSequence = sequence,
            TerminalDigest = digest.ToUpperInvariant(),
            TerminalAnchorRequired = anchorRequired,
        };
        EnsureCurrent(marker);
        Write(updated, true);
        return updated;
    }

    public ImportMarker MarkArchiveDurable(ImportMarker marker) =>
        Advance(marker, ImportPhase.ArchiveDurable);

    public ImportMarker AuthoriseAnchorRetirement(ImportMarker marker) =>
        Advance(marker, ImportPhase.AnchorRetirementAuthorised);

    public ImportMarker MarkAnchorRetired(ImportMarker marker) =>
        Advance(marker, ImportPhase.AnchorRetired);

    private ImportMarker Advance(ImportMarker marker, ImportPhase phase)
    {
        ArgumentNullException.ThrowIfNull(marker);
        if(phase < marker.Phase)
            throw new InvalidOperationException(
                $"Recovery import marker cannot move backwards from {marker.Phase} to {phase}");

        if(phase == marker.Phase)
            return marker;

        var updated = marker with { Phase = phase };
        EnsureCurrent(marker);
        Write(updated, true);
        return updated;
    }

    public void RemoveAfterRetirement()
    {
        var directory = Path.GetDirectoryName(Filename)!;
        RemoveCheckpoint();
        File.Delete(Filename);
        RemoveDirectorySyncCheckpoint();
        DirectorySync(directory);
    }

    private void Write(ImportMarker marker, bool replace)
    {
        var directory = Path.GetDirectoryName(Filename)!;
        EnsureDirectoryDurable();
        var temporary = Path.Combine(directory,
            $".{Path.GetFileName(Filename)}.{Guid.NewGuid():N}.tmp");
        var archiveBytes = Encoding.UTF8.GetBytes(marker.ArchiveFilename);
        var content = string.Join('\n',
            marker.Origins != null ? "miningcore-share-recovery-import-v8" :
            marker.Ledger == null ? "miningcore-share-recovery-import-v2" :
                marker.Ledger.Length==64 ? "miningcore-share-recovery-import-v3" :
                IsLiveTcpLedger(marker.Ledger) ? "miningcore-share-recovery-import-v7" :
                IsLiveSocketLedger(marker.Ledger) ? "miningcore-share-recovery-import-v6" :
                IsSocketLedger(marker.Ledger) ? "miningcore-share-recovery-import-v5" : "miningcore-share-recovery-import-v4",
            $"recoveryPathSha256={ShareRecoveryFatalState.ComputeRecoveryPathHash(RecoveryFilename)}",
            $"phase={marker.Phase.ToString().ToLowerInvariant()}",
            $"fileHash={marker.FileHash.ToUpperInvariant()}",
            $"recordCount={marker.RecordCount.ToString(CultureInfo.InvariantCulture)}",
            $"archivePathBase64={Convert.ToBase64String(archiveBytes)}",
            $"terminalAnchorRequired={marker.TerminalAnchorRequired.ToString().ToLowerInvariant()}",
            $"terminalSequence={marker.TerminalSequence?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}",
            $"terminalDigest={marker.TerminalDigest ?? "(none)"}", string.Empty);
        if(marker.Ledger != null)
            content += $"ledger={marker.Ledger}\n";
        if(marker.Origins != null)
            content += $"origins={marker.Origins}\n";
        if(marker.RequireManifest)
            content += "requireCommittedManifest=true\n";

        try
        {
            using(var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                stream.Write(bytes);
                stream.Flush(true);
            }

            WriteCheckpoint(marker.Phase);
            File.Move(temporary, Filename, replace);
            DirectorySync(directory);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // The published marker or original failure remains authoritative.
            }
        }
    }

    private ImportMarker Read(FileStream stream)
    {
        var lines = RecoveryStateFile.ReadAllLinesStable(stream, Filename,
            EnumerateEntries);
        string origins=null;
        if(lines.Length>0 && lines[0]=="miningcore-share-recovery-import-v8")
        {
            if(lines.Length is not (11 or 12) || !lines[9].StartsWith("ledger=",StringComparison.Ordinal) ||
                !(IsLiveSocketLedger(lines[9][7..]) || IsLiveTcpLedger(lines[9][7..])) ||
                !lines[10].StartsWith("origins=",StringComparison.Ordinal) || !RecoveryJournalOrigins.ValidBinding(origins=lines[10][8..]))
                throw new InvalidDataException("Malformed recovery origin binding; preserve source and marker");
            lines=[..lines[..10],..lines[11..]];
            lines[0]=IsLiveSocketLedger(lines[9][7..]) ? "miningcore-share-recovery-import-v6" : "miningcore-share-recovery-import-v7";
        }
        var requireManifest=lines.Length==11 && lines[10]=="requireCommittedManifest=true" &&
            lines[0] is "miningcore-share-recovery-import-v6" or "miningcore-share-recovery-import-v7";
        if(requireManifest) lines=lines[..10];
        var legacy = lines.Length == 6 &&
            lines[0] == "miningcore-share-recovery-import-v1";
        var current = lines.Length == 9 &&
            lines[0] == "miningcore-share-recovery-import-v2";
        var bound = lines.Length == 10 && lines[0] == "miningcore-share-recovery-import-v3";
        string ledger = null;
        var scoped = lines.Length == 10 && lines[0] == "miningcore-share-recovery-import-v4";
        var socket = lines.Length == 10 && lines[0] == "miningcore-share-recovery-import-v5";
        var liveSocket = lines.Length == 10 && lines[0] == "miningcore-share-recovery-import-v6";
        var liveTcp = lines.Length == 10 && lines[0] == "miningcore-share-recovery-import-v7";
        if(bound || scoped || socket || liveSocket || liveTcp)
        {
            if(!lines[9].StartsWith("ledger=", StringComparison.Ordinal) || !ValidLedger(ledger = lines[9][7..]) ||
               bound != (ledger.Length==64) || socket != IsSocketLedger(ledger) ||
               liveSocket != IsLiveSocketLedger(ledger) || liveTcp != IsLiveTcpLedger(ledger))
                throw new InvalidDataException("Malformed recovery ledger identity; preserve source and marker");
            current = true;
        }
        if(!legacy && !current ||
           !lines[1].StartsWith("recoveryPathSha256=", StringComparison.Ordinal) ||
           !lines[2].StartsWith("phase=", StringComparison.Ordinal) ||
           !lines[3].StartsWith("fileHash=", StringComparison.Ordinal) ||
           !lines[4].StartsWith("recordCount=", StringComparison.Ordinal) ||
           !lines[5].StartsWith("archivePathBase64=", StringComparison.Ordinal) ||
           current &&
           (!lines[6].StartsWith("terminalAnchorRequired=", StringComparison.Ordinal) ||
            !lines[7].StartsWith("terminalSequence=", StringComparison.Ordinal) ||
            !lines[8].StartsWith("terminalDigest=", StringComparison.Ordinal)))
            throw new InvalidDataException(
                $"Recovery-import marker {Filename} is malformed");

        var actualPath = lines[1]["recoveryPathSha256=".Length..];
        var phaseText = lines[2]["phase=".Length..];
        var fileHash = lines[3]["fileHash=".Length..];
        var recordCountText = lines[4]["recordCount=".Length..];
        var archiveText = lines[5]["archivePathBase64=".Length..];
        var expectedPath = ShareRecoveryFatalState.ComputeRecoveryPathHash(
            RecoveryFilename);

        if(!string.Equals(actualPath, expectedPath, StringComparison.Ordinal) ||
           !Enum.TryParse<ImportPhase>(phaseText, true, out var phase) ||
           legacy && phase is not (ImportPhase.Pending or ImportPhase.Committed) ||
           fileHash.Length != 64 || !fileHash.All(Uri.IsHexDigit) ||
           !int.TryParse(recordCountText, NumberStyles.None,
               CultureInfo.InvariantCulture, out var recordCount) || recordCount < 0)
            throw new InvalidDataException(
                $"Recovery-import marker {Filename} contains invalid identity or import data");

        string archiveFilename;
        try
        {
            archiveFilename = Path.GetFullPath(Encoding.UTF8.GetString(
                Convert.FromBase64String(archiveText)));
        }
        catch(Exception ex) when(ex is FormatException or ArgumentException or
                                  NotSupportedException)
        {
            throw new InvalidDataException(
                $"Recovery-import marker {Filename} contains an invalid archive path", ex);
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var recoveryDirectory = Path.GetFullPath(
            Path.GetDirectoryName(RecoveryFilename)!);
        var archiveDirectory = Path.GetFullPath(
            Path.GetDirectoryName(archiveFilename)!);
        var expectedArchivePrefix = Path.GetFileName(RecoveryFilename) +
            ".imported-";
        var archiveName = Path.GetFileName(archiveFilename);

        if(!string.Equals(archiveDirectory, recoveryDirectory, comparison) ||
           string.IsNullOrEmpty(archiveName) ||
           !archiveName.StartsWith(expectedArchivePrefix, comparison))
            throw new InvalidDataException(
                $"Recovery-import marker {Filename} must name an archive in the exact recovery-source " +
                $"directory with basename prefix {expectedArchivePrefix}");

        long? terminalSequence = null;
        string terminalDigest = null;
        var terminalAnchorRequired = false;

        if(current)
        {
            var requiredText = lines[6]["terminalAnchorRequired=".Length..];
            var sequenceText = lines[7]["terminalSequence=".Length..];
            terminalDigest = lines[8]["terminalDigest=".Length..];
            if(!bool.TryParse(requiredText, out terminalAnchorRequired))
                throw new InvalidDataException(
                    $"Recovery-import marker {Filename} contains an invalid terminal-anchor requirement");

            if(sequenceText != "(none)")
            {
                if(!long.TryParse(sequenceText, NumberStyles.None,
                       CultureInfo.InvariantCulture, out var parsedSequence) ||
                   parsedSequence < 0)
                    throw new InvalidDataException(
                        $"Recovery-import marker {Filename} contains an invalid terminal sequence");

                terminalSequence = parsedSequence;
            }

            if(terminalDigest == "(none)")
                terminalDigest = null;

            ValidateTerminalState(terminalSequence, terminalDigest,
                terminalAnchorRequired);
        }

        return new ImportMarker(phase, fileHash, recordCount, archiveFilename,
            terminalSequence, terminalDigest, terminalAnchorRequired, ledger,requireManifest,origins);
    }

    public static void EnsureTerminalStateMatches(ImportMarker marker,
        long sequence, string digest, bool anchorRequired)
    {
        ArgumentNullException.ThrowIfNull(marker);
        if(marker.TerminalSequence != sequence ||
           !string.Equals(marker.TerminalDigest, digest,
               StringComparison.OrdinalIgnoreCase) ||
           marker.TerminalAnchorRequired != anchorRequired)
            throw new InvalidDataException(
                "Committed recovery source terminal state no longer matches its durable import marker");
    }

    private static void ValidateTerminalState(long? sequence, string digest,
        bool anchorRequired)
    {
        if(sequence.HasValue != (digest != null) ||
           sequence < 0 ||
           digest != null && (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) ||
           anchorRequired && !sequence.HasValue)
            throw new InvalidDataException(
                "Recovery import terminal state is incomplete or malformed");
    }

    internal enum ImportPhase
    {
        Pending,
        Committed,
        ArchiveDurable,
        AnchorRetirementAuthorised,
        AnchorRetired,
    }

    private static bool IsSocketLedger(string ledger) =>
        ledger.StartsWith("beam:unix:", StringComparison.Ordinal) || ledger.StartsWith("shares:unix:", StringComparison.Ordinal);

    private static bool IsLiveSocketLedger(string ledger) =>
        ledger.StartsWith("beam:unix-live:", StringComparison.Ordinal) || ledger.StartsWith("shares:unix-live:", StringComparison.Ordinal);

    private static bool IsLiveTcpLedger(string ledger) =>
        ledger.StartsWith("beam:tcp-live:", StringComparison.Ordinal) || ledger.StartsWith("shares:tcp-live:", StringComparison.Ordinal);

    private static bool ValidLedger(string ledger)
    {
        var digest=ledger.StartsWith("beam:",StringComparison.Ordinal) ? ledger[5..] :
            ledger.StartsWith("shares:",StringComparison.Ordinal) ? ledger[7..] : ledger;
        if(IsSocketLedger(ledger))
            digest=digest[5..];
        else if(IsLiveSocketLedger(ledger))
            digest=digest["unix-live:".Length..];
        else if(IsLiveTcpLedger(ledger))
            digest=digest["tcp-live:".Length..];
        return digest.Length==64 && digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    internal sealed record ImportMarker(ImportPhase Phase, string FileHash,
        int RecordCount, string ArchiveFilename, long? TerminalSequence = null,
        string TerminalDigest = null, bool TerminalAnchorRequired = false, string Ledger = null, bool RequireManifest=false,string Origins=null);
}
