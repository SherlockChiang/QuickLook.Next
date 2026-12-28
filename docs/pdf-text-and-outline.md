# Text selection and table of contents of a PDF

RasterHost draws the pages with the PDF engine of Windows, which knows neither the text nor the table of
contents. ParserHost reads both from the same file with the Rust parser that already serves the search.

## From the file to the marks

1. The App reopens the pinned file for ParserHost (`PreviewInputPreparer`), like for the search. Nothing is
   read before someone moves the mouse over the pages, presses `Ctrl+A` or `O`, or has the panel open.
2. `PdfDocumentOpenHandle` transfers the HANDLE. ParserHost parses the file once, drops the pictures and
   fonts it does not need, and answers with the number of pages and the titles. The document stays open until
   `PdfDocumentClose`; the HANDLE does not.
3. `PdfPagesOpen` names that document by its request ID and asks for up to 8 pages. Each page comes with its
   text and with lines of it: a corner, a height, a direction and the width of every UTF-16 unit, in
   hundredths of a point from the top left corner of the page as it is shown. The text is the one the search
   has.
4. `PdfDocumentSource` keeps the last 128 pages. `PdfTextSelector` turns the mouse into a range of text, and
   `PdfTextSelection` draws it above the pages, whose surfaces would cover it.

A document whose number of pages differs from the shown one, or a page whose shape differs by more than 2 %,
is not marked, because the marks would be in the wrong places.

## Limits

| | |
| --- | --- |
| File | 128 MiB, 250,000 objects |
| Pages of one document that can be read | 250,000 |
| Text of a page, unpacked content of a page | 64 KiB, 8 MiB |
| Pages and text in one answer | 8 pages, 256 KiB |
| Titles, depth, length of a title | 5,000, 16 levels, 200 characters |
| Unpacked streams that an open document keeps | 64 MiB |
| Text copied at once | 4,000,000 characters |

ParserHost may use 512 MiB, and a manual of 4,000 pages takes 300 of them. `ParserHostSupervisor` therefore
lets it hold one parsed PDF at a time: a search closes the open document first, and the next page that is
wanted opens it again. Requests for pages, opening and searching wait for each other, before their time limits
begin. A host that fails while it reads a file does not get that file again. One that ended for another reason,
such as a search that was given up, gets it up to three times.

## What cannot be selected

- Scanned pages. They have no text, and the preview says so.
- Text in fonts that do not tell which characters their glyphs are. It is left out.
- Text of annotations and form fields, which are drawn by Windows but are not part of the page.
