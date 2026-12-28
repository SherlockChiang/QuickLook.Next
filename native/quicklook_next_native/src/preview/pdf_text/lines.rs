//! Joins the glyphs of a page to text, and remembers where on the page each character is.

use std::collections::VecDeque;

use serde::Serialize;

use super::characters::is_ideographic;

const MAX_LINES: usize = 8_192;
/// All sizes are in hundredths of a point, which is fine enough and short to write.
const UNITS_PER_POINT: f64 = 100.0;
const DIRECTION_UNITS: f64 = 10_000.0;
/// Glyphs in the last lines that a new one may cover. Bold text is often the same text twice.
const REMEMBERED_GLYPHS: usize = 512;

/// Text on one line of the page. Its box starts at `x`, `y` and goes `advances` far along the
/// direction, and `height` far to the right hand of it, which is down for ordinary text.
#[derive(Serialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct TextLine {
    /// Where the line starts in the text of the page, in UTF-16 code units.
    start: usize,
    x: i32,
    y: i32,
    height: i32,
    /// One for each UTF-16 code unit.
    advances: Vec<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    direction: Option<[i32; 2]>,
}

/// A piece of text where the page shows it, in points from its top left corner.
#[derive(Clone, Debug)]
pub(super) struct PlacedGlyph {
    /// Where it starts on the base line.
    pub(super) x: f64,
    pub(super) y: f64,
    /// The direction of reading, one long.
    pub(super) dx: f64,
    pub(super) dy: f64,
    pub(super) advance: f64,
    pub(super) size: f64,
    pub(super) ascent: f64,
    pub(super) descent: f64,
}

impl PlacedGlyph {
    /// How far a point is along and beside the line of this glyph.
    pub(super) fn offset_of(&self, x: f64, y: f64) -> (f64, f64) {
        let (x, y) = (x - self.x, y - self.y);
        (x * self.dx + y * self.dy, y * self.dx - x * self.dy)
    }

    pub(super) fn is_parallel(&self, other: &Self) -> bool {
        self.dx * other.dx + self.dy * other.dy > 0.999
    }
}

pub(super) struct PageText {
    pub(super) text: String,
    pub(super) lines: Vec<TextLine>,
    pub(super) is_truncated: bool,
}

pub(super) struct TextLines {
    max_bytes: usize,
    text: String,
    text_units: usize,
    lines: Vec<TextLine>,
    is_truncated: bool,
    current: Option<OpenLine>,
    recent: VecDeque<(char, f64, f64)>,
    was_covered: bool,
}

struct OpenLine {
    first: PlacedGlyph,
    text: String,
    /// Where each UTF-16 code unit starts, along the line.
    stops: Vec<f64>,
    end: f64,
    last_size: f64,
    ascent: f64,
    descent: f64,
}

impl TextLines {
    pub(super) fn new(max_bytes: usize) -> Self {
        Self {
            max_bytes,
            text: String::new(),
            text_units: 0,
            lines: Vec::new(),
            is_truncated: false,
            current: None,
            recent: VecDeque::new(),
            was_covered: false,
        }
    }

    pub(super) fn is_full(&self) -> bool {
        self.is_truncated
    }

    pub(super) fn push(&mut self, text: &str, glyph: &PlacedGlyph) {
        let Some(character) = text.chars().next() else {
            return;
        };
        let follows = self
            .current
            .as_ref()
            .and_then(|line| line.gap_before(glyph));
        // Only text that starts somewhere else can lie on earlier text.
        if follows.is_none() || self.was_covered {
            self.was_covered = character != ' ' && self.is_covered(character, glyph);
            if self.was_covered {
                return;
            }
        }
        match (&mut self.current, follows) {
            (Some(line), Some(gap)) => line.push(text, glyph, gap),
            _ => {
                self.end_line();
                self.current = Some(OpenLine::new(text, glyph));
            }
        }
        if self
            .current
            .as_ref()
            .is_some_and(|line| line.text.len() > self.max_bytes)
        {
            self.end_line();
        }
        if character != ' ' {
            if self.recent.len() == REMEMBERED_GLYPHS {
                self.recent.pop_front();
            }
            self.recent.push_back((character, glyph.x, glyph.y));
        }
    }

    pub(super) fn finish(mut self) -> PageText {
        self.end_line();
        PageText {
            text: self.text,
            lines: self.lines,
            is_truncated: self.is_truncated,
        }
    }

    fn is_covered(&self, character: char, glyph: &PlacedGlyph) -> bool {
        let near = glyph.size * 0.15;
        self.recent.iter().any(|&(other, x, y)| {
            other == character && (x - glyph.x).abs() < near && (y - glyph.y).abs() < near
        })
    }

    fn end_line(&mut self) {
        let Some(line) = self.current.take() else {
            return;
        };
        if self.is_truncated || line.text.trim().is_empty() {
            return;
        }
        let separator = usize::from(!self.text.is_empty());
        if self.lines.len() == MAX_LINES
            || self.text.len() + separator + line.text.len() > self.max_bytes
        {
            self.is_truncated = true;
            return;
        }
        if separator == 1 {
            self.text.push('\n');
            self.text_units += 1;
        }
        self.text.push_str(&line.text);
        let units = line.stops.len();
        self.lines.push(line.finish(self.text_units));
        self.text_units += units;
    }
}

impl OpenLine {
    fn new(text: &str, glyph: &PlacedGlyph) -> Self {
        let mut line = Self {
            first: glyph.clone(),
            text: String::new(),
            stops: Vec::new(),
            end: 0.0,
            last_size: glyph.size,
            ascent: glyph.ascent,
            descent: glyph.descent,
        };
        line.append(text, 0.0, glyph.advance);
        line
    }

    /// The space between this line and a glyph that goes on with it, or nothing if it does not.
    fn gap_before(&self, glyph: &PlacedGlyph) -> Option<f64> {
        let (along, beside) = self.first.offset_of(glyph.x, glyph.y);
        let gap = along - self.end;
        // Raised and lowered text stays in its line, and accents are put over their letter.
        (self.first.is_parallel(glyph)
            && beside.abs() < 0.5 * self.first.size.max(glyph.size)
            && gap > -0.6 * self.last_size.max(glyph.size)
            && along >= 0.0)
            .then_some(gap)
    }

    fn push(&mut self, text: &str, glyph: &PlacedGlyph, gap: f64) {
        let (_, beside) = self.first.offset_of(glyph.x, glyph.y);
        self.ascent = self.ascent.max(glyph.ascent - beside);
        self.descent = self.descent.max(glyph.descent + beside);
        let before = self.text.chars().next_back().unwrap_or(' ');
        let after = text.chars().next().unwrap_or(' ');
        // Words in justified Chinese and Japanese text have gaps, but no spaces.
        let is_dense = is_ideographic(before) || is_ideographic(after);
        let size = self.last_size.min(glyph.size);
        let is_word = gap > size * if is_dense { 0.6 } else { 0.15 };
        let start = (self.end + gap).max(self.stops.last().copied().unwrap_or(0.0));
        if is_word && before != ' ' && after != ' ' {
            self.append(" ", self.end, gap);
        }
        self.append(text, start, glyph.advance);
        self.last_size = glyph.size;
    }

    /// The characters of one glyph, such as a ligature, share its width.
    fn append(&mut self, text: &str, start: f64, advance: f64) {
        let characters = text.chars().count().max(1) as f64;
        for (index, character) in text.chars().enumerate() {
            self.stops.push(start + advance * index as f64 / characters);
            if character.len_utf16() == 2 {
                self.stops
                    .push(start + advance * (index + 1) as f64 / characters);
            }
        }
        self.text.push_str(text);
        self.end = start + advance;
    }

    fn finish(self, start: usize) -> TextLine {
        let first = &self.first;
        let units = |value: f64| (value * UNITS_PER_POINT).round() as i32;
        let ends = self.stops[1..].iter().chain([&self.end]);
        let advances = self
            .stops
            .iter()
            .zip(ends)
            .map(|(from, to)| units(*to).saturating_sub(units(*from)).max(0))
            .collect();
        TextLine {
            start,
            x: units(first.x + first.dy * self.ascent),
            y: units(first.y - first.dx * self.ascent),
            height: units(self.ascent + self.descent).max(1),
            advances,
            direction: (first.dx < 0.9999)
                .then(|| [first.dx, first.dy].map(|part| (part * DIRECTION_UNITS).round() as i32)),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{PageText, PlacedGlyph, TextLines};

    /// Text of a font whose glyphs are half as wide as it is high.
    fn write(lines: &mut TextLines, text: &str, x: f64, y: f64, size: f64) {
        for (index, character) in text.chars().enumerate() {
            let glyph = at(x + index as f64 * size / 2.0, y, size);
            lines.push(&character.to_string(), &glyph);
        }
    }

    fn at(x: f64, y: f64, size: f64) -> PlacedGlyph {
        PlacedGlyph {
            x,
            y,
            dx: 1.0,
            dy: 0.0,
            advance: size / 2.0,
            size,
            ascent: size * 0.8,
            descent: size * 0.2,
        }
    }

    fn page(write: impl FnOnce(&mut TextLines)) -> PageText {
        let mut lines = TextLines::new(1_000);
        write(&mut lines);
        lines.finish()
    }

    #[test]
    fn gaps_become_spaces_and_new_lines() {
        let page = page(|lines| {
            write(lines, "one", 10.0, 20.0, 10.0);
            write(lines, "two", 28.0, 20.0, 10.0);
            write(lines, "x", 43.5, 20.0, 10.0);
            // Raised, and then back on the line.
            write(lines, "2", 48.5, 16.0, 6.0);
            write(lines, "=4", 51.5, 20.0, 10.0);
            write(lines, "next", 10.0, 32.0, 10.0);
            write(lines, "   ", 10.0, 44.0, 10.0);
            write(lines, "left", 5.0, 44.0, 10.0);
        });
        assert_eq!(page.text, "one twox2=4\nnext\nleft");
        assert_eq!(page.lines.len(), 3);
        let line = &page.lines[0];
        assert_eq!((line.start, line.x, line.y), (0, 1_000, 1_120));
        assert_eq!(line.height, 1_080);
        assert_eq!(
            line.advances,
            [500, 500, 500, 300, 500, 500, 550, 500, 300, 500, 500]
        );
        assert_eq!(page.lines[1].start, 12);
        assert!(!page.is_truncated);
    }

    #[test]
    fn chinese_text_gets_no_spaces_from_justification() {
        let page = page(|lines| {
            for (index, character) in "中文字".chars().enumerate() {
                let mut glyph = at(10.0 + index as f64 * 14.0, 20.0, 10.0);
                glyph.advance = 10.0;
                lines.push(&character.to_string(), &glyph);
            }
        });
        assert_eq!(page.text, "中文字");
        // The gap belongs to the character before it, so that a selection has no holes.
        assert_eq!(page.lines[0].advances, [1_400, 1_400, 1_000]);
    }

    #[test]
    fn text_that_is_drawn_twice_is_there_once() {
        let page = page(|lines| {
            write(lines, "bold", 10.0, 20.0, 10.0);
            write(lines, "bold", 10.4, 20.0, 10.0);
            write(lines, "!", 30.4, 20.0, 10.0);
            write(lines, "bold", 10.0, 32.0, 10.0);
        });
        assert_eq!(page.text, "bold!\nbold");
    }

    #[test]
    fn one_glyph_may_be_several_characters() {
        let page = page(|lines| {
            lines.push("ffi", &at(0.0, 10.0, 12.0));
            lines.push("😀", &at(6.0, 10.0, 12.0));
        });
        assert_eq!(page.lines[0].advances, [200, 200, 200, 600, 0]);
    }

    #[test]
    fn turned_text_keeps_its_direction() {
        let page = page(|lines| {
            for (index, character) in "up".chars().enumerate() {
                let mut glyph = at(100.0, 200.0 - index as f64 * 5.0, 10.0);
                (glyph.dx, glyph.dy) = (0.0, -1.0);
                lines.push(&character.to_string(), &glyph);
            }
        });
        assert_eq!(page.text, "up");
        let line = &page.lines[0];
        assert_eq!((line.x, line.y), (9_200, 20_000));
        assert_eq!(line.direction, Some([0, -10_000]));
        assert_eq!(line.advances, [500, 500]);
    }

    #[test]
    fn long_pages_end_at_a_line() {
        let mut lines = TextLines::new(10);
        write(&mut lines, "first", 0.0, 10.0, 10.0);
        write(&mut lines, "second", 0.0, 22.0, 10.0);
        write(&mut lines, "3", 0.0, 34.0, 10.0);
        let page = lines.finish();
        assert_eq!(page.text, "first");
        assert!(page.is_truncated);
    }
}
