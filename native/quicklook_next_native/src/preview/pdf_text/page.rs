//! Follows the content of a page to where it shows text.

use std::sync::Arc;

use lopdf::{Dictionary, Document, Object, ObjectId, Stream};

use super::characters;
use super::content::{ContentReader, Operand};
use super::font::{as_number, value, Font, Fonts};
use super::lines::{PageText, PlacedGlyph, TextLines};
use super::{check_cancelled, ReaderPreviewError, MAX_PDF_PAGE_DECOMPRESSED_BYTES};
use crate::CancelCallback;

const MAX_FORM_DEPTH: u32 = 8;
const MAX_SAVED_STATES: usize = 256;
const MAX_PAGE_TREE_DEPTH: usize = 64;
/// Even an empty form costs something to look at.
const MIN_CONTENT_COST: usize = 64;
const OPERATORS_BETWEEN_CHECKS: u32 = 4_096;

/// `x' = a x + c y + e`, `y' = b x + d y + f`
#[derive(Clone, Copy, Debug)]
pub(super) struct Matrix([f64; 6]);

impl Matrix {
    const IDENTITY: Self = Self([1.0, 0.0, 0.0, 1.0, 0.0, 0.0]);

    /// This one first, and then the other.
    fn then(self, next: Self) -> Self {
        let ([a, b, c, d, e, f], [na, nb, nc, nd, ne, nf]) = (self.0, next.0);
        Self([
            a * na + b * nc,
            a * nb + b * nd,
            c * na + d * nc,
            c * nb + d * nd,
            e * na + f * nc + ne,
            e * nb + f * nd + nf,
        ])
    }

    pub(super) fn point(&self, x: f64, y: f64) -> (f64, f64) {
        let [a, b, c, d, e, f] = self.0;
        (a * x + c * y + e, b * x + d * y + f)
    }

    fn vector(&self, x: f64, y: f64) -> (f64, f64) {
        let [a, b, c, d, ..] = self.0;
        (a * x + c * y, b * x + d * y)
    }

    fn of(operands: &[Operand]) -> Option<Self> {
        let mut values = [0.0; 6];
        if operands.len() < 6 {
            return None;
        }
        for (value, operand) in values.iter_mut().zip(operands) {
            *value = operand.number()?;
        }
        Some(Self(values))
    }
}

/// What a page shows: a part of the paper, turned the way people read it.
pub(super) struct PageGeometry {
    pub(super) width: f64,
    pub(super) height: f64,
    /// From the coordinates of the document to points from the top left corner of what is shown.
    pub(super) to_view: Matrix,
}

impl PageGeometry {
    pub(super) fn of(document: &Document, page: ObjectId) -> Self {
        let whole = Self::area(document, page, b"MediaBox").unwrap_or([0.0, 0.0, 612.0, 792.0]);
        let shown = Self::area(document, page, b"CropBox")
            .map(|crop| {
                [
                    crop[0].max(whole[0]),
                    crop[1].max(whole[1]),
                    crop[2].min(whole[2]),
                    crop[3].min(whole[3]),
                ]
            })
            .filter(|shown| shown[2] > shown[0] && shown[3] > shown[1])
            .unwrap_or(whole);
        let [left, bottom, right, top] = shown;
        let (width, height) = (right - left, top - bottom);
        let turns = inherited(document, page, b"Rotate")
            .and_then(as_number)
            .map_or(0, |angle| (angle / 90.0).round() as i64);
        let (width, height, matrix) = match turns.rem_euclid(4) {
            0 => (width, height, [1.0, 0.0, 0.0, -1.0, -left, top]),
            1 => (height, width, [0.0, 1.0, 1.0, 0.0, -bottom, -left]),
            2 => (width, height, [-1.0, 0.0, 0.0, 1.0, right, -bottom]),
            _ => (height, width, [0.0, -1.0, -1.0, 0.0, top, right]),
        };
        Self {
            width,
            height,
            to_view: Matrix(matrix),
        }
    }

    fn area(document: &Document, page: ObjectId, key: &[u8]) -> Option<[f64; 4]> {
        let Object::Array(corners) = inherited(document, page, key)? else {
            return None;
        };
        let mut area = [0.0; 4];
        if corners.len() < 4 {
            return None;
        }
        for (value, corner) in area.iter_mut().zip(corners) {
            *value = as_number(document.dereference(corner).ok()?.1)?;
        }
        let [x0, y0, x1, y1] = area;
        let area = [x0.min(x1), y0.min(y1), x0.max(x1), y0.max(y1)];
        (area[2] > area[0] && area[3] > area[1]).then_some(area)
    }
}

/// A page and what it belongs to, up to the root of the page tree.
fn page_and_parents(document: &Document, page: ObjectId) -> impl Iterator<Item = &Dictionary> {
    let mut next = document.get_dictionary(page).ok();
    std::iter::from_fn(move || {
        let node = next?;
        next = value(document, node, b"Parent").and_then(|parent| parent.as_dict().ok());
        Some(node)
    })
    .take(MAX_PAGE_TREE_DEPTH)
}

fn inherited<'a>(document: &'a Document, page: ObjectId, key: &[u8]) -> Option<&'a Object> {
    page_and_parents(document, page).find_map(|node| value(document, node, key))
}

/// Reads the text of a page. Its content may be damaged; whatever can be read is returned.
pub(super) fn read_page(
    document: &Document,
    fonts: &Fonts,
    page: ObjectId,
    geometry: &PageGeometry,
    max_text_bytes: usize,
    cancel_cb: Option<CancelCallback>,
) -> Result<PageText, ReaderPreviewError> {
    let mut reader = PageReader {
        document,
        fonts,
        geometry,
        budget: MAX_PDF_PAGE_DECOMPRESSED_BYTES,
        operators: 0,
        cancel_cb,
        lines: TextLines::new(max_text_bytes),
        replacement: None,
        marks: 0,
    };
    let content = reader.page_content(page)?;
    let resources: Vec<&Dictionary> = page_and_parents(document, page)
        .filter_map(|node| value(document, node, b"Resources")?.as_dict().ok())
        .collect();
    reader.follow(&content, &resources, State::new(geometry.to_view), 0)?;
    reader.end_replacement();
    Ok(reader.lines.finish())
}

struct PageReader<'a> {
    document: &'a Document,
    fonts: &'a Fonts,
    geometry: &'a PageGeometry,
    /// How many bytes of content may still be read.
    budget: usize,
    operators: u32,
    cancel_cb: Option<CancelCallback>,
    lines: TextLines,
    replacement: Option<Replacement>,
    /// How many parts of the content are marked right now.
    marks: u32,
}

/// Text that the file gives for a part of the page, instead of what the glyphs there stand for.
struct Replacement {
    mark: u32,
    text: String,
    glyphs: Vec<(String, PlacedGlyph)>,
}

#[derive(Clone)]
struct State {
    to_view: Matrix,
    font: Option<Arc<Font>>,
    size: f64,
    character_spacing: f64,
    word_spacing: f64,
    stretch: f64,
    leading: f64,
    rise: f64,
}

impl State {
    fn new(to_view: Matrix) -> Self {
        Self {
            to_view,
            font: None,
            size: 0.0,
            character_spacing: 0.0,
            word_spacing: 0.0,
            stretch: 1.0,
            leading: 0.0,
            rise: 0.0,
        }
    }
}

impl<'a> PageReader<'a> {
    fn page_content(&mut self, page: ObjectId) -> Result<Vec<u8>, ReaderPreviewError> {
        let mut content = Vec::new();
        for part in self.document.get_page_contents(page) {
            if let Ok(Object::Stream(stream)) = self.document.get_object(part) {
                content.extend(self.stream_content(stream)?);
                content.push(b'\n');
            }
        }
        Ok(content)
    }

    fn stream_content(&mut self, stream: &Stream) -> Result<Vec<u8>, ReaderPreviewError> {
        let content = match stream.get_plain_content_with_limit(self.budget) {
            Ok(content) => content,
            Err(error) if super::is_limit_error(&error) => {
                return Err(ReaderPreviewError::LimitExceeded)
            }
            Err(_) => Vec::new(),
        };
        self.budget = self
            .budget
            .saturating_sub(content.len().max(MIN_CONTENT_COST));
        Ok(content)
    }

    fn follow(
        &mut self,
        content: &[u8],
        resources: &[&'a Dictionary],
        mut state: State,
        depth: u32,
    ) -> Result<(), ReaderPreviewError> {
        let mut saved: Vec<State> = Vec::new();
        let (mut text, mut line) = (Matrix::IDENTITY, Matrix::IDENTITY);
        let mut reader = ContentReader::new(content);
        let mut operands = Vec::new();
        while let Some(operator) = reader.next(&mut operands) {
            self.operators += 1;
            if self.operators.is_multiple_of(OPERATORS_BETWEEN_CHECKS) {
                check_cancelled(self.cancel_cb)?;
            }
            if self.lines.is_full() {
                break;
            }
            let number = |index: usize| operands.get(index).and_then(Operand::number);
            match operator {
                b"q" if saved.len() < MAX_SAVED_STATES => saved.push(state.clone()),
                b"Q" => {
                    if let Some(earlier) = saved.pop() {
                        state = earlier;
                    }
                }
                b"cm" => {
                    if let Some(matrix) = Matrix::of(&operands) {
                        state.to_view = matrix.then(state.to_view);
                    }
                }
                b"BT" => (text, line) = (Matrix::IDENTITY, Matrix::IDENTITY),
                b"Tc" => state.character_spacing = number(0).unwrap_or(0.0),
                b"Tw" => state.word_spacing = number(0).unwrap_or(0.0),
                b"Tz" => state.stretch = number(0).unwrap_or(100.0) / 100.0,
                b"TL" => state.leading = number(0).unwrap_or(0.0),
                b"Ts" => state.rise = number(0).unwrap_or(0.0),
                b"Tf" => {
                    if let (Some(name), Some(size)) =
                        (operands.first().and_then(Operand::name), number(1))
                    {
                        state.font = self
                            .resource(resources, b"Font", name)
                            .and_then(|font| font.as_dict().ok())
                            .map(|font| self.fonts.get(self.document, font));
                        state.size = size;
                    }
                }
                b"gs" => self.use_state(resources, &operands, &mut state),
                b"Td" | b"TD" => {
                    if let (Some(x), Some(y)) = (number(0), number(1)) {
                        if operator == b"TD" {
                            state.leading = -y;
                        }
                        line = Matrix([1.0, 0.0, 0.0, 1.0, x, y]).then(line);
                        text = line;
                    }
                }
                b"Tm" => {
                    if let Some(matrix) = Matrix::of(&operands) {
                        (text, line) = (matrix, matrix);
                    }
                }
                b"T*" | b"'" | b"\"" => {
                    if operator == b"\"" {
                        state.word_spacing = number(0).unwrap_or(0.0);
                        state.character_spacing = number(1).unwrap_or(0.0);
                    }
                    line = Matrix([1.0, 0.0, 0.0, 1.0, 0.0, -state.leading]).then(line);
                    text = line;
                    if let Some(string) = operands.last().and_then(Operand::string) {
                        self.show(string, &state, &mut text);
                    }
                }
                b"Tj" => {
                    if let Some(string) = operands.last().and_then(Operand::string) {
                        self.show(string, &state, &mut text);
                    }
                }
                b"TJ" => {
                    if let Some(Operand::Array(parts)) = operands.last() {
                        for part in parts {
                            match part {
                                Operand::String(string) => self.show(string, &state, &mut text),
                                Operand::Number(back) => {
                                    text = moved(&state, -back / 1000.0 * state.size).then(text);
                                }
                                _ => {}
                            }
                        }
                    }
                }
                b"BMC" | b"BDC" => {
                    self.marks += 1;
                    self.start_replacement(resources, operands.get(1));
                }
                b"EMC" => {
                    if self
                        .replacement
                        .as_ref()
                        .is_some_and(|r| r.mark == self.marks)
                    {
                        self.end_replacement();
                    }
                    self.marks = self.marks.saturating_sub(1);
                }
                b"Do" if depth < MAX_FORM_DEPTH => {
                    let object = operands
                        .first()
                        .and_then(Operand::name)
                        .and_then(|name| self.resource(resources, b"XObject", name));
                    if let Some(Object::Stream(form)) = object {
                        self.follow_form(form, resources, &state, depth)?;
                    }
                }
                _ => {}
            }
        }
        Ok(())
    }

    fn resource(
        &self,
        resources: &[&'a Dictionary],
        category: &[u8],
        name: &[u8],
    ) -> Option<&'a Object> {
        resources.iter().find_map(|resources| {
            let category = value(self.document, resources, category)?.as_dict().ok()?;
            value(self.document, category, name)
        })
    }

    fn use_state(&self, resources: &[&'a Dictionary], operands: &[Operand], state: &mut State) {
        let font = operands
            .first()
            .and_then(Operand::name)
            .and_then(|name| self.resource(resources, b"ExtGState", name))
            .and_then(|parameters| parameters.as_dict().ok())
            .and_then(|parameters| value(self.document, parameters, b"Font"));
        if let Some(Object::Array(font)) = font {
            if let [font, size] = font.as_slice() {
                let font = self.document.dereference(font).ok();
                if let (Some((_, Object::Dictionary(font))), Some(size)) = (font, as_number(size)) {
                    state.font = Some(self.fonts.get(self.document, font));
                    state.size = size;
                }
            }
        }
    }

    fn follow_form(
        &mut self,
        form: &'a Stream,
        resources: &[&'a Dictionary],
        state: &State,
        depth: u32,
    ) -> Result<(), ReaderPreviewError> {
        let subtype = value(self.document, &form.dict, b"Subtype");
        if subtype.and_then(|subtype| subtype.as_name().ok()) != Some(b"Form".as_slice()) {
            return Ok(());
        }
        let content = self.stream_content(form)?;
        let mut state = state.clone();
        if let Some(Object::Array(matrix)) = value(self.document, &form.dict, b"Matrix") {
            let matrix: Vec<_> = matrix.iter().filter_map(as_number).collect();
            if let Ok(matrix) = <[f64; 6]>::try_from(matrix) {
                state.to_view = Matrix(matrix).then(state.to_view);
            }
        }
        let own = value(self.document, &form.dict, b"Resources").and_then(|own| own.as_dict().ok());
        let resources: Vec<_> = own.into_iter().chain(resources.iter().copied()).collect();
        self.follow(&content, &resources, state, depth + 1)
    }

    fn show(&mut self, string: &[u8], state: &State, text: &mut Matrix) {
        let Some(font) = &state.font else {
            return;
        };
        font.show(string, |glyph| {
            let mut spacing = state.character_spacing;
            if glyph.is_space_code {
                spacing += state.word_spacing;
            }
            // Down is below zero, for the spacing as well.
            let down = if font.is_vertical { -1.0 } else { 1.0 };
            let advance = glyph.width * state.size + spacing * down;
            let next = moved(state, advance * down);
            if !glyph.text.is_empty() {
                if let Some(placed) = self.place(font, advance, state, text) {
                    self.add(glyph.text, placed);
                }
            }
            *text = next.then(*text);
            !self.lines.is_full()
        });
    }

    fn place(
        &self,
        font: &Font,
        advance: f64,
        state: &State,
        text: &Matrix,
    ) -> Option<PlacedGlyph> {
        let to_view = Matrix([state.stretch, 0.0, 0.0, 1.0, 0.0, state.rise])
            .then(*text)
            .then(state.to_view);
        let (x, y) = to_view.point(0.0, 0.0);
        let (along, across) = if font.is_vertical {
            ((0.0, -1.0), (1.0, 0.0))
        } else {
            ((1.0, 0.0), (0.0, 1.0))
        };
        let (dx, dy) = to_view.vector(along.0, along.1);
        let (ux, uy) = to_view.vector(across.0, across.1);
        // Some programs draw with a size below zero, which turns the text around.
        let sign = state.size.signum();
        let (length, scale) = (dx.hypot(dy), ux.hypot(uy));
        let size = scale * state.size.abs();
        let advance = (advance * sign * length).max(0.0);
        let placed = PlacedGlyph {
            x,
            y,
            dx: dx / length * sign,
            dy: dy / length * sign,
            advance,
            size,
            ascent: font.ascent * size,
            descent: font.descent * size,
        };
        // Half of a glyph that nobody can see does no harm, but text beside the page does.
        let (middle, half) = (advance / 2.0, size / 4.0);
        let (center_x, center_y) = (
            x + placed.dx * middle + placed.dy * half,
            y + placed.dy * middle - placed.dx * half,
        );
        let is_shown = (0.0..=self.geometry.width).contains(&center_x)
            && (0.0..=self.geometry.height).contains(&center_y);
        (length > 0.0 && size > 0.05 && advance.is_finite() && size.is_finite() && is_shown)
            .then_some(placed)
    }

    fn add(&mut self, text: &str, glyph: PlacedGlyph) {
        match &mut self.replacement {
            Some(replacement) => replacement.glyphs.push((text.to_owned(), glyph)),
            None => self.lines.push(text, &glyph),
        }
    }

    fn start_replacement(&mut self, resources: &[&'a Dictionary], properties: Option<&Operand>) {
        if self.replacement.is_some() {
            return;
        }
        let bytes = match properties {
            Some(Operand::Dictionary(entries)) => entries
                .iter()
                .find(|(key, _)| key == b"ActualText")
                .and_then(|(_, text)| text.string())
                .map(<[u8]>::to_vec),
            Some(Operand::Name(name)) => self
                .resource(resources, b"Properties", name)
                .and_then(|properties| properties.as_dict().ok())
                .and_then(|properties| value(self.document, properties, b"ActualText"))
                .and_then(|text| text.as_str().ok())
                .map(<[u8]>::to_vec),
            _ => None,
        };
        let Some(bytes) = bytes else {
            return;
        };
        let decoded = lopdf::decode_text_string(&Object::string_literal(bytes)).unwrap_or_default();
        let mut text = String::new();
        decoded
            .chars()
            .for_each(|character| characters::push(&mut text, character));
        self.replacement = Some(Replacement {
            mark: self.marks,
            text,
            glyphs: Vec::new(),
        });
    }

    fn end_replacement(&mut self) {
        let Some(Replacement { text, glyphs, .. }) = self.replacement.take() else {
            return;
        };
        let (Some((_, first)), Some((_, last))) = (glyphs.first(), glyphs.last()) else {
            return;
        };
        let (along, beside) = first.offset_of(last.x, last.y);
        let is_one_line = first.is_parallel(last)
            && along >= 0.0
            && beside.abs() < first.size.max(last.size) / 2.0;
        if text.is_empty() {
            // Said to be nothing to read, such as a line of dots.
        } else if is_one_line {
            let mut whole = first.clone();
            whole.advance = along + last.advance;
            self.lines.push(&text, &whole);
        } else {
            for (text, glyph) in &glyphs {
                self.lines.push(text, glyph);
            }
        }
    }
}

/// A step along the line in the coordinates of the text.
fn moved(state: &State, advance: f64) -> Matrix {
    let is_vertical = state.font.as_ref().is_some_and(|font| font.is_vertical);
    let (x, y) = if is_vertical {
        (0.0, advance)
    } else {
        (advance * state.stretch, 0.0)
    };
    Matrix([1.0, 0.0, 0.0, 1.0, x, y])
}
