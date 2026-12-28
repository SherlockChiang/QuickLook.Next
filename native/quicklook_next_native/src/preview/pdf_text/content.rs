//! Splits page content, and the CMaps of fonts, into operators and their operands. Damaged parts
//! are skipped: the rest of a page is still worth reading.

/// More belong to no operator. A text array holds its strings as one operand.
const MAX_OPERANDS: usize = 65_536;
const MAX_ELEMENTS: usize = 65_536;
const MAX_NESTING: u32 = 16;

#[derive(Debug, PartialEq)]
pub(super) enum Operand {
    Number(f64),
    Name(Vec<u8>),
    String(Vec<u8>),
    Array(Vec<Operand>),
    Dictionary(Vec<(Vec<u8>, Operand)>),
    Other,
}

impl Operand {
    pub(super) fn number(&self) -> Option<f64> {
        match self {
            Self::Number(value) => Some(*value),
            _ => None,
        }
    }

    pub(super) fn name(&self) -> Option<&[u8]> {
        match self {
            Self::Name(name) => Some(name),
            _ => None,
        }
    }

    pub(super) fn string(&self) -> Option<&[u8]> {
        match self {
            Self::String(bytes) => Some(bytes),
            _ => None,
        }
    }
}

enum Token<'a> {
    Operand(Operand),
    Keyword(&'a [u8]),
    /// The end of an array or a dictionary.
    Close,
}

pub(super) struct ContentReader<'a> {
    data: &'a [u8],
    at: usize,
}

impl<'a> ContentReader<'a> {
    pub(super) fn new(data: &'a [u8]) -> Self {
        Self { data, at: 0 }
    }

    /// The next operator, with what stood before it. Inline images are passed over.
    pub(super) fn next(&mut self, operands: &mut Vec<Operand>) -> Option<&'a [u8]> {
        operands.clear();
        loop {
            match self.token(0)? {
                Token::Operand(operand) => {
                    if operands.len() == MAX_OPERANDS {
                        operands.clear();
                    }
                    operands.push(operand);
                }
                Token::Keyword(b"BI") => {
                    operands.clear();
                    self.skip_inline_image();
                }
                Token::Keyword(b"true" | b"false" | b"null") => operands.push(Operand::Other),
                Token::Keyword(keyword) => return Some(keyword),
                Token::Close => {}
            }
        }
    }

    fn token(&mut self, nesting: u32) -> Option<Token<'a>> {
        self.skip_blank();
        let byte = *self.data.get(self.at)?;
        self.at += 1;
        Some(match byte {
            b'(' => Token::Operand(Operand::String(self.literal())),
            b'<' if self.data.get(self.at) == Some(&b'<') => {
                self.at += 1;
                Token::Operand(self.dictionary(nesting + 1))
            }
            b'<' => Token::Operand(Operand::String(self.hexadecimal())),
            b'>' => {
                if self.data.get(self.at) == Some(&b'>') {
                    self.at += 1;
                }
                Token::Close
            }
            b'[' => Token::Operand(self.array(nesting + 1)),
            b']' => Token::Close,
            b'/' => Token::Operand(Operand::Name(self.name())),
            b'{' | b'}' | b')' => Token::Operand(Operand::Other),
            _ => {
                self.at -= 1;
                let word = self.word();
                match number(word) {
                    Some(value) => Token::Operand(Operand::Number(value)),
                    None => Token::Keyword(word),
                }
            }
        })
    }

    fn skip_blank(&mut self) {
        while let Some(&byte) = self.data.get(self.at) {
            if byte == b'%' {
                while !matches!(self.data.get(self.at), None | Some(b'\r' | b'\n')) {
                    self.at += 1;
                }
            } else if is_blank(byte) {
                self.at += 1;
            } else {
                break;
            }
        }
    }

    /// Everything up to the next separator, and at least one byte.
    fn word(&mut self) -> &'a [u8] {
        let start = self.at;
        self.at += 1;
        while self
            .data
            .get(self.at)
            .is_some_and(|byte| !is_separator(*byte))
        {
            self.at += 1;
        }
        &self.data[start..self.at]
    }

    fn name(&mut self) -> Vec<u8> {
        let mut name = Vec::new();
        while let Some(&byte) = self.data.get(self.at).filter(|byte| !is_separator(**byte)) {
            let escaped = (byte == b'#')
                .then(|| self.data.get(self.at + 1..self.at + 3))
                .flatten()
                .and_then(|digits| Some(hex_digit(digits[0])? << 4 | hex_digit(digits[1])?));
            name.push(escaped.unwrap_or(byte));
            self.at += if escaped.is_some() { 3 } else { 1 };
        }
        name
    }

    fn literal(&mut self) -> Vec<u8> {
        let mut bytes = Vec::new();
        let mut open = 1;
        while let Some(&byte) = self.data.get(self.at) {
            self.at += 1;
            match byte {
                b'(' => open += 1,
                b')' => {
                    open -= 1;
                    if open == 0 {
                        break;
                    }
                }
                b'\\' => {
                    self.escape(&mut bytes);
                    continue;
                }
                _ => {}
            }
            bytes.push(byte);
        }
        bytes
    }

    fn escape(&mut self, bytes: &mut Vec<u8>) {
        let Some(&byte) = self.data.get(self.at) else {
            return;
        };
        self.at += 1;
        match byte {
            b'n' => bytes.push(b'\n'),
            b'r' => bytes.push(b'\r'),
            b't' => bytes.push(b'\t'),
            b'b' => bytes.push(8),
            b'f' => bytes.push(12),
            // The string goes on in the next line.
            b'\n' => {}
            b'\r' => {
                if self.data.get(self.at) == Some(&b'\n') {
                    self.at += 1;
                }
            }
            b'0'..=b'7' => {
                let mut value = u32::from(byte - b'0');
                for _ in 0..2 {
                    match self.data.get(self.at) {
                        Some(&digit @ b'0'..=b'7') => {
                            value = value * 8 + u32::from(digit - b'0');
                            self.at += 1;
                        }
                        _ => break,
                    }
                }
                bytes.push(value as u8);
            }
            other => bytes.push(other),
        }
    }

    fn hexadecimal(&mut self) -> Vec<u8> {
        let mut bytes = Vec::new();
        let mut high = None;
        while let Some(&byte) = self.data.get(self.at) {
            self.at += 1;
            if byte == b'>' {
                break;
            }
            let Some(digit) = hex_digit(byte) else {
                continue;
            };
            match high.take() {
                Some(first) => bytes.push(first << 4 | digit),
                None => high = Some(digit),
            }
        }
        if let Some(first) = high {
            bytes.push(first << 4);
        }
        bytes
    }

    fn array(&mut self, nesting: u32) -> Operand {
        let mut elements = Vec::new();
        self.elements(nesting, |element| elements.push(element));
        Operand::Array(elements)
    }

    fn dictionary(&mut self, nesting: u32) -> Operand {
        let mut entries = Vec::new();
        let mut key = None;
        self.elements(nesting, |element| match (key.take(), element) {
            (None, Operand::Name(name)) => key = Some(name),
            (None, _) => {}
            (Some(name), value) => entries.push((name, value)),
        });
        Operand::Dictionary(entries)
    }

    fn elements(&mut self, nesting: u32, mut add: impl FnMut(Operand)) {
        // Deeper ones are read as if they had ended here, which cannot go on for ever.
        if nesting > MAX_NESTING {
            return;
        }
        let mut count = 0;
        while let Some(token) = self.token(nesting) {
            let element = match token {
                Token::Close => return,
                Token::Operand(operand) => operand,
                Token::Keyword(_) => Operand::Other,
            };
            count += 1;
            if count <= MAX_ELEMENTS {
                add(element);
            }
        }
    }

    // Its data may contain anything, also the two letters that end it.
    fn skip_inline_image(&mut self) {
        loop {
            match self.token(0) {
                None => return,
                Some(Token::Keyword(b"ID")) => break,
                Some(_) => {}
            }
        }
        let mut at = self.at;
        while let Some(found) = self.data[at.min(self.data.len())..]
            .windows(2)
            .position(|pair| pair == b"EI")
        {
            let end = at + found;
            at = end + 2;
            let following = &self.data[at..];
            if is_blank(self.data[end - 1])
                && following.first().is_none_or(|byte| is_separator(*byte))
                && following
                    .iter()
                    .take(12)
                    .all(|byte| is_blank(*byte) || (b' '..=b'~').contains(byte))
            {
                self.at = at;
                return;
            }
        }
        self.at = self.data.len();
    }
}

fn is_blank(byte: u8) -> bool {
    matches!(byte, 0 | b'\t' | b'\n' | 12 | b'\r' | b' ')
}

fn is_separator(byte: u8) -> bool {
    is_blank(byte)
        || matches!(
            byte,
            b'(' | b')' | b'<' | b'>' | b'[' | b']' | b'{' | b'}' | b'/' | b'%'
        )
}

fn hex_digit(byte: u8) -> Option<u8> {
    (byte as char).to_digit(16).map(|digit| digit as u8)
}

/// Reads what programs write for numbers, such as `-.5`, `4.` and `--3`.
fn number(word: &[u8]) -> Option<f64> {
    let digits = word
        .iter()
        .position(|byte| !matches!(byte, b'+' | b'-'))
        .unwrap_or(word.len());
    let is_negative = word[..digits].contains(&b'-');
    let mut value = 0.0;
    let mut fraction = 0.0;
    let mut has_digit = false;
    for &byte in &word[digits..] {
        match byte {
            b'0'..=b'9' if fraction == 0.0 => {
                value = value * 10.0 + f64::from(byte - b'0');
                has_digit = true;
            }
            b'0'..=b'9' => {
                value += f64::from(byte - b'0') * fraction;
                fraction /= 10.0;
                has_digit = true;
            }
            b'.' if fraction == 0.0 => fraction = 0.1,
            _ if has_digit => break,
            _ => return None,
        }
    }
    has_digit.then_some(if is_negative { -value } else { value })
}

#[cfg(test)]
mod tests {
    use super::{ContentReader, Operand};

    fn read(content: &[u8]) -> Vec<(String, Vec<Operand>)> {
        let mut reader = ContentReader::new(content);
        let mut operations = Vec::new();
        let mut operands = Vec::new();
        while let Some(operator) = reader.next(&mut operands) {
            operations.push((
                String::from_utf8_lossy(operator).into_owned(),
                std::mem::take(&mut operands),
            ));
        }
        operations
    }

    #[test]
    fn operators_come_with_their_operands() {
        let operations = read(
            b"/F#311 12.5 Tf % comment\n-.5 --3 Td[(a\\(b\\051\\n)-250<4 1b>]TJ \
              /Span<</ActualText(x)/N[1 2]/B true>>BDC",
        );
        let names: Vec<_> = operations.iter().map(|(name, _)| name.as_str()).collect();
        assert_eq!(names, ["Tf", "Td", "TJ", "BDC"]);
        assert_eq!(operations[0].1[0].name(), Some(b"F11".as_slice()));
        assert_eq!(operations[0].1[1].number(), Some(12.5));
        assert_eq!(operations[1].1[0].number(), Some(-0.5));
        assert_eq!(operations[1].1[1].number(), Some(-3.0));
        assert_eq!(
            operations[2].1,
            [Operand::Array(vec![
                Operand::String(b"a(b)\n".to_vec()),
                Operand::Number(-250.0),
                Operand::String(b"A\xb0".to_vec()),
            ])]
        );
        let Operand::Dictionary(entries) = &operations[3].1[1] else {
            panic!("no dictionary");
        };
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].1.string(), Some(b"x".as_slice()));
    }

    #[test]
    fn inline_images_are_passed_over() {
        let operations = read(b"q BI /W 2 /H 1 ID \x01EI\xff EI\x02(\nEI Q 1 g");
        let names: Vec<_> = operations.iter().map(|(name, _)| name.as_str()).collect();
        assert_eq!(names, ["q", "Q", "g"]);
    }

    #[test]
    fn damaged_content_ends_without_an_answer_but_without_harm() {
        for content in [
            b"(never closed".as_slice(),
            b"<41",
            b"[[[[",
            b"<</A",
            b"BI ID",
            b"BI /W 1 ID \x00\x01",
            b") > >> ] } #",
            b"/",
            b"\\",
        ] {
            read(content);
        }
        let nested = [b"[".repeat(100_000), b" 1 Tj".to_vec()].concat();
        read(&nested);
    }
}
