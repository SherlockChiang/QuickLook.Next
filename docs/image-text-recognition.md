# Image text recognition

`T` reads the text of a still image so that it can be selected and copied. The work is done by
`Windows.Media.Ocr`, which comes with Windows, needs no network and no download by Lumpeek, and is
available without a special processor. Which languages it reads depends on the languages installed in
Windows; without any, the App says so and where to add one.

## Where it runs

RasterHost reads the text (`preview.image.text.open`), because it already owns the pinned source and
the decoders, and because the recognizer then works on untrusted pixels outside the App. One request
runs at a time and a newer one replaces it. The answer is structured text with positions, bounded to
4,000 lines, 30,000 words and 200 characters a word, and is checked by the host before it is sent and
by the App before it is used. The response also has to fit the control pipe after JSON escaping.
When any bound is reached the App labels the result as partial. Selecting a smaller area can
recover more text. The text itself is never written to a log.

## Size

- An image is read at the size of the file when one decode of 12 megapixels holds it. Larger photos
  are scaled down to that.
- A long screenshot is not scaled down as long as it has at most 50 megapixels, because its text would
  become unreadable. It is read in overlapping pieces; each word counts for the piece that owns its center.
- Small pictures are enlarged up to twice. If the text in a large picture turns out to be lower than
  26 pixels, it is read again in smaller, enlarged pieces.

The factor comes from a measurement with 40 lines of `README_CN.md` in two fonts, comparing the Chinese
characters. With Microsoft YaHei, enlarging twice lowered the share of wrong characters from 32% to 11%
at 14 pixels, from 13% to 7% at 16 and from 10% to 4% at 20. At 36 pixels it did not help.

## Two recognizers

The Chinese recognizer reads Latin letters as well, but breaks numbers and addresses: `2026-12-28`
becomes `2026 一 12 一 28`. The English one reads these and turns Chinese characters into nonsense. Both
run when Windows has both, and `ImageTextMerger` keeps the characters of one and the words of the
other. With only the Chinese one, marks between digits or letters are corrected and spaces come from
the gaps between the words. The user's language order decides which recognizer of each kind is used,
so Chinese and Japanese are not read at the same time.

## Limits

- Text that stands on its side is read after the view is turned with `R`, which reads the image again.
- Animations are not read: their frames are in the App only.
- Handwriting, vertical writing and strongly distorted text are up to Windows and often fail.
- Selection works by words, or by characters in Chinese and Japanese.
