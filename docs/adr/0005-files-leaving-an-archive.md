# ADR-0005: Copy a file out of an archive before another program gets it

- Status: Accepted
- Date: 2026-12-30, several files at once added 2026-12-31

## Context

A file in an archive has no path of its own. For its preview, it lies in a
temporary file that the App deletes as soon as the preview moves on. Until now
such a file could not be dragged, copied or shared, because another program
would have received a path that disappears.

People open an archive to find one file and use it elsewhere. The name of that
file comes from the archive and is not trusted. The archive may also come from
the internet, and Windows marks such files so that programs open them with care.

## Decision

Another program only ever gets a copy that was made for it, never the temporary
file of a preview. `ArchiveEntryExports` writes it from the pinned, read-only
HANDLE of the extracted entry into a folder of its own. The route to that entry
does not change: ParserHost extracts it from the retained archive, within the
limits for the size, the ratio and the time of an extraction.

The name is the last part of the name in the archive, made safe by
`ArchiveExportName`: no path, no stream, no control characters, no device name,
and no characters that turn the direction of the text and so hide the extension.

The mark of the archive (`Zone.Identifier`) goes to the extracted entry and to
every copy, before the content is written. Without it, no copy is made. A mark
that cannot be read counts as "from the internet". An archive inside another one
passes on the mark of the outer one.

No program reports when it has read a file, and some say that they refused one
that they took. So the App does not delete a copy when a drag ends. A copy that
nobody got is deleted with its preview. The others stay, at most 32 files or
512 MiB, and none for more than a day. These limits hold for what lies on the
disk, including the copies of earlier runs. The folder is one that other programs
can read: an installed package has its own temporary folder for that.

A program may change the copy that it got. So every copy is given away once, and
the next use gets a new one from the archive. "Extract to" keeps its copy to
itself and deletes it as soon as the file is saved or the dialog is cancelled.

Several rows, or a folder of the archive with all that is in it, take the same
route file by file. `ArchiveExtractPlan` gives each file one target below the
folder that was asked for: every part of the way gets a safe name of its own, two
entries never share one, and what exists already keeps its name. For another
program they lie in one folder of the App and are given away, counted and deleted
as one, at most 1000 files and 512 MiB. "Extract to" writes up to 4 GiB straight
into the chosen folder. `ArchiveBatchWriter` counts the bytes that it gets, not
those that the archive claims, and removes what it made if it has to stop. A
listing that is not complete does not offer its folders.

## Consequences

- Dragging, copying, sharing and "Extract to" share one way out of an archive.
- Files over 64 MiB and encrypted entries stay inside. Of several files, the App
  says how many were left out.
- A copy may lie in the temporary folder of the user for up to a day.
- New ways to pass on an entry have to use `FileTransferOffer.CaptureEntries` or
  the offer of the shown file, and must call `HandOver` once a program has it, or
  `Claim` for a use of our own with an end.

## Verification

- `src/QuickLook.Next.App/ArchiveEntryExports.cs`
- `src/QuickLook.Next.App/ArchiveExportName.cs`
- `src/QuickLook.Next.App/ArchiveExtractPlan.cs`
- `src/QuickLook.Next.App/ArchiveBatchWriter.cs`
- `src/QuickLook.Next.App/FileZoneMark.cs`
- `tests/QuickLook.Next.Core.Tests/ArchiveEntryExportsTests.cs`
- `tests/QuickLook.Next.Core.Tests/ArchiveExportNameTests.cs`
- `tests/QuickLook.Next.Core.Tests/ArchiveExtractPlanTests.cs`
- `tests/QuickLook.Next.Core.Tests/ArchiveBatchTests.cs`
- `tests/QuickLook.Next.Core.Tests/FileZoneMarkTests.cs`
- `tools/guard-architecture.ps1`
