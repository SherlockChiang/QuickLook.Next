//! Character maps: which bytes of a string make one code, and what a code stands for.

use super::content::{ContentReader, Operand};

/// No font has more glyphs. Entries after that are left out.
const MAX_ENTRIES: usize = 131_072;

#[derive(Default)]
pub(super) struct CMap {
    /// How many bytes a code has, by the range that its bytes are in.
    code_spaces: Vec<(usize, u32, u32)>,
    unicode: Vec<Range<Text>>,
    /// The character identifiers of a font, for its widths.
    identifiers: Vec<Range<u32>>,
    pub(super) is_vertical: bool,
}

struct Range<T> {
    first: u32,
    last: u32,
    target: T,
}

enum Text {
    /// The character of the first code. The others follow it.
    Character(u32),
    String(Box<str>),
}

impl CMap {
    pub(super) fn parse(data: &[u8]) -> Self {
        let mut map = Self::default();
        let mut reader = ContentReader::new(data);
        let mut operands = Vec::new();
        while let Some(operator) = reader.next(&mut operands) {
            match operator {
                b"endcodespacerange" => map.add_code_spaces(&operands),
                b"endbfchar" => {
                    for pair in operands.chunks_exact(2) {
                        if let (Some((_, code)), Some(text)) = (code(&pair[0]), pair[1].string()) {
                            map.add_text(code, code, text);
                        }
                    }
                }
                b"endbfrange" => {
                    for range in operands.chunks_exact(3) {
                        map.add_text_range(range);
                    }
                }
                b"endcidchar" => {
                    for pair in operands.chunks_exact(2) {
                        if let (Some((_, code)), Some(id)) = (code(&pair[0]), pair[1].number()) {
                            map.add_identifiers(code, code, id);
                        }
                    }
                }
                b"endcidrange" => {
                    for range in operands.chunks_exact(3) {
                        if let (Some((_, first)), Some((_, last)), Some(id)) =
                            (code(&range[0]), code(&range[1]), range[2].number())
                        {
                            map.add_identifiers(first, last, id);
                        }
                    }
                }
                b"def" => {
                    if let [.., Operand::Name(name), Operand::Number(value)] = operands.as_slice() {
                        if name == b"WMode" {
                            map.is_vertical = *value == 1.0;
                        }
                    }
                }
                _ => {}
            }
        }
        // Of two entries for a code, the later one stays the later one.
        map.unicode.sort_by_key(|range| range.first);
        map.identifiers.sort_by_key(|range| range.first);
        map
    }

    /// The next code of a string and how many bytes it has.
    pub(super) fn next_code(&self, bytes: &[u8]) -> (u32, usize) {
        let mut code = 0;
        for (index, &byte) in bytes.iter().take(4).enumerate() {
            code = code << 8 | u32::from(byte);
            let length = index + 1;
            if self.code_spaces.iter().any(|&(bytes, first, last)| {
                bytes == length && (0..bytes).all(|at| in_range(code, first, last, at))
            }) {
                return (code, length);
            }
        }
        // Not a code of this font. Most have two bytes.
        let length = self
            .code_spaces
            .iter()
            .map(|space| space.0)
            .min()
            .unwrap_or(2);
        let length = length.min(bytes.len()).max(1);
        let code = bytes[..length]
            .iter()
            .fold(0, |code, byte| code << 8 | u32::from(*byte));
        (code, length)
    }

    /// Appends what a code stands for, if the map tells.
    pub(super) fn text(&self, code: u32, mut push: impl FnMut(char)) -> bool {
        match find(&self.unicode, code) {
            Some((offset, Text::Character(first))) => {
                match first.checked_add(offset).and_then(char::from_u32) {
                    Some(character) => push(character),
                    None => return false,
                }
            }
            Some((_, Text::String(text))) => text.chars().for_each(push),
            None => return false,
        }
        true
    }

    pub(super) fn identifier(&self, code: u32) -> Option<u32> {
        find(&self.identifiers, code).map(|(offset, first)| first.saturating_add(offset))
    }

    fn add_code_spaces(&mut self, operands: &[Operand]) {
        for pair in operands.chunks_exact(2) {
            if let (Some((length, first)), Some((_, last))) = (code(&pair[0]), code(&pair[1])) {
                if self.code_spaces.len() < 256 {
                    self.code_spaces.push((length, first, last));
                }
            }
        }
    }

    fn add_text_range(&mut self, range: &[Operand]) {
        let (Some((_, first)), Some((_, last))) = (code(&range[0]), code(&range[1])) else {
            return;
        };
        match &range[2] {
            Operand::String(text) => self.add_text(first, last, text),
            Operand::Array(texts) => {
                for (code, text) in (first..=last).zip(texts) {
                    if let Some(text) = text.string() {
                        self.add_text(code, code, text);
                    }
                }
            }
            _ => {}
        }
    }

    fn add_text(&mut self, first: u32, last: u32, text: &[u8]) {
        if last < first {
            return;
        }
        // Some programs write one byte for a character.
        let mut units: Vec<u16> = match text {
            [byte] => vec![u16::from(*byte)],
            _ => text
                .chunks_exact(2)
                .map(|pair| u16::from_be_bytes([pair[0], pair[1]]))
                .collect(),
        };
        let mut characters = char::decode_utf16(units.iter().copied());
        if let (Some(Ok(character)), None) = (characters.next(), characters.next()) {
            self.add_unicode(first, last, Text::Character(character.into()));
            return;
        }
        // Only the last byte of a longer text counts on.
        for code in first..=last.min(first.saturating_add(255)) {
            self.add_unicode(
                code,
                code,
                Text::String(String::from_utf16_lossy(&units).into()),
            );
            match units.last_mut() {
                Some(unit) => *unit = unit.wrapping_add(1),
                None => break,
            }
        }
    }

    fn add_unicode(&mut self, first: u32, last: u32, target: Text) {
        if self.unicode.len() < MAX_ENTRIES {
            self.unicode.push(Range {
                first,
                last,
                target,
            });
        }
    }

    fn add_identifiers(&mut self, first: u32, last: u32, id: f64) {
        if last >= first && self.identifiers.len() < MAX_ENTRIES {
            self.identifiers.push(Range {
                first,
                last,
                target: id as u32,
            });
        }
    }
}

fn code(operand: &Operand) -> Option<(usize, u32)> {
    let bytes = operand
        .string()
        .filter(|bytes| (1..=4).contains(&bytes.len()))?;
    let value = bytes
        .iter()
        .fold(0, |code, byte| code << 8 | u32::from(*byte));
    Some((bytes.len(), value))
}

fn in_range(code: u32, first: u32, last: u32, byte: usize) -> bool {
    let of = |value: u32| (value >> (8 * byte)) as u8;
    (of(first)..=of(last)).contains(&of(code))
}

fn find<T>(ranges: &[Range<T>], code: u32) -> Option<(u32, &T)> {
    let after = ranges.partition_point(|range| range.first <= code);
    let range = ranges[..after].last().filter(|range| code <= range.last)?;
    Some((code - range.first, &range.target))
}

#[cfg(test)]
mod tests {
    use super::CMap;

    fn text(map: &CMap, code: u32) -> String {
        let mut text = String::new();
        map.text(code, |character| text.push(character));
        text
    }

    #[test]
    fn codes_become_text() {
        let map = CMap::parse(
            b"1 begincodespacerange <0000> <FFFF> endcodespacerange\n\
              3 beginbfchar <0003> <0020> <0010> <00660069> <0011> <D83DDE00> endbfchar\n\
              2 beginbfrange <0020> <0022> <4E00> <0030> <0031> [<0041> <00420043>] endbfrange",
        );
        assert_eq!(map.next_code(&[0, 3, 9]), (3, 2));
        assert_eq!(text(&map, 3), " ");
        assert_eq!(text(&map, 0x10), "fi");
        assert_eq!(text(&map, 0x11), "😀");
        assert_eq!(text(&map, 0x22), "\u{4E02}");
        assert_eq!(text(&map, 0x23), "");
        assert_eq!(text(&map, 0x31), "BC");
    }

    #[test]
    fn codes_may_have_different_lengths() {
        let map = CMap::parse(
            b"/WMode 1 def 2 begincodespacerange <00> <80> <8140> <FEFE> endcodespacerange \
              2 begincidrange <20> <7e> 1 <8140> <817e> 633 endcidrange",
        );
        assert!(map.is_vertical);
        assert_eq!(map.next_code(b"A\x81"), (0x41, 1));
        assert_eq!(map.next_code(b"\x81\x41"), (0x8141, 2));
        // The second byte is in no range, and there may be none.
        assert_eq!(map.next_code(b"\x81\x20"), (0x81, 1));
        assert_eq!(map.next_code(b"\x81"), (0x81, 1));
        assert_eq!(map.identifier(0x41), Some(34));
        assert_eq!(map.identifier(0x8141), Some(634));
        assert_eq!(map.identifier(0x9999), None);
    }

    #[test]
    fn damaged_maps_are_read_as_far_as_they_go() {
        let map = CMap::parse(
            b"1 beginbfrange <05> <01> <0041> <00> <FFFFFFFF> <00410042> <> <1> <2> endbfrange \
              beginbfchar <07> endbfchar beginbfchar <09> <0039>",
        );
        assert_eq!(text(&map, 0), "AB");
        assert_eq!(text(&map, 5), "AG");
        assert_eq!(text(&map, 300), "");
    }
}
