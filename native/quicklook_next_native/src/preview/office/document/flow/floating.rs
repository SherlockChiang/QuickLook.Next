//! Places pictures, shapes and text boxes in the text or on the page.
use super::super::super::super::types::{OfficeBlockDto, OfficeDrawingDto, OfficeLayoutItemDto};
use super::super::super::super::{OfficeResult, OFFICE_EMUS_PER_DIP};
use super::super::super::drawing_text::{CharacterStyle, ListStyle, DIPS_PER_POINT};
use super::super::super::geometry::round;
use super::super::super::package::alternate_content;
use super::super::super::shapes::{DocumentText, DrawingContext, Frame};
use super::super::super::theme::Color;
use super::super::super::xml::XmlNode;
use super::{
    filler, Converter, PageGeometry, ParagraphBuilder, Piece, Scope, TabTarget, MAX_NESTING,
};

pub(super) struct Picture {
    items: Vec<OfficeLayoutItemDto>,
    width: f64,
    height: f64,
}

impl<'a> Converter<'a> {
    fn drawing_context<'d>(
        &'d self,
        part: &'d str,
        shape_text: &'d ListStyle,
        document_text: &'d DocumentText<'d>,
    ) -> DrawingContext<'d>
    where
        'a: 'd,
    {
        DrawingContext {
            office: self.office,
            package: self.package,
            parts: self.parts,
            part,
            palette: self.theme.palette,
            shape_text,
            placeholders: None,
            skip_placeholders: false,
            table_styles: None,
            document_text: Some(document_text),
            slide_number: None,
        }
    }

    /// The items of a drawing's graphic inside `frame`.
    fn graphic(
        &self,
        data: XmlNode<'_>,
        frame: Frame,
        scope: &Scope<'_>,
    ) -> OfficeResult<Vec<OfficeLayoutItemDto>> {
        let shape_text = ListStyle::default();
        let document_text = |node: XmlNode<'_>, width: f64, color: Option<Color>| {
            if scope.depth >= MAX_NESTING {
                return Vec::new();
            }
            let inner = Scope {
                width,
                page: None,
                origin: None,
                table: None,
                color,
                depth: scope.depth + 1,
                ..*scope
            };
            self.container(node, &inner)
                .map(|(blocks, _)| blocks)
                .unwrap_or_default()
        };
        let mut items = Vec::new();
        self.drawing_context(scope.part, &shape_text, &document_text)
            .add_graphic(data, frame, &mut items)?;
        Ok(items)
    }

    /// Emits collected inline pictures, side by side as long as they fit.
    pub(super) fn flush_pictures(
        &self,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) {
        if builder.pictures.is_empty() {
            return;
        }
        let available = builder.available();
        let mut rows: Vec<Vec<Picture>> = Vec::new();
        let mut used = f64::INFINITY;
        for picture in builder.pictures.drain(..) {
            if used + picture.width > available * 1.02 {
                rows.push(Vec::new());
                used = 0.0;
            }
            used += picture.width;
            if let Some(row) = rows.last_mut() {
                row.push(picture);
            }
        }
        let count = rows.len();
        for (index, row) in rows.into_iter().enumerate() {
            let height = row.iter().map(|picture| picture.height).fold(0.0, f64::max);
            let mut x = 0.0;
            let mut items = Vec::new();
            for picture in row {
                for mut item in picture.items {
                    item.x = round(item.x + x);
                    // Pictures in one line stand on its baseline.
                    item.y = round(item.y + height - picture.height);
                    item.z_index = items.len();
                    items.push(item);
                }
                x += picture.width;
            }
            pieces.push(Piece::Block {
                block: OfficeBlockDto {
                    drawing: Some(Box::new(OfficeDrawingDto {
                        width: round(x),
                        height: round(height),
                        alignment: builder
                            .props
                            .alignment
                            .filter(|value| matches!(*value, "center" | "right")),
                        indent: round(builder.left + builder.first_line.max(0.0)),
                        space_before: if index == 0 && !builder.continued {
                            round(builder.before)
                        } else {
                            0.0
                        },
                        space_after: if index + 1 == count {
                            round(builder.after)
                        } else {
                            0.0
                        },
                        items,
                    })),
                    ..OfficeBlockDto::default()
                },
                keep_next: builder.props.keep_next == Some(true),
            });
        }
        builder.continued = true;
        builder.has_output = true;
    }

    pub(super) fn drawing(
        &self,
        node: XmlNode<'_>,
        characters: &CharacterStyle,
        scope: &Scope<'_>,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        for holder in node.children() {
            let Some(data) = holder.path(&["graphic", "graphicData"]) else {
                continue;
            };
            if holder
                .child("docPr")
                .is_some_and(|node| node.flag("hidden") == Some(true))
            {
                continue;
            }
            let extent = holder.child("extent");
            let size = |name: &str| {
                let value = extent.and_then(|node| node.number(name)).unwrap_or(0.0);
                (value / OFFICE_EMUS_PER_DIP).clamp(0.0, 10_000.0)
            };
            let (mut width, mut height) = (size("cx"), size("cy"));
            if holder.is("inline") {
                let items = self.graphic(
                    data,
                    Frame {
                        width,
                        height,
                        ..Frame::default()
                    },
                    scope,
                )?;
                self.add_inline(items, width, height, characters, builder, pieces);
                continue;
            }
            if !holder.is("anchor") {
                continue;
            }
            if let Some(page) = scope.page {
                if let Some(value) = relative_size(holder, "sizeRelH", "pctWidth", page) {
                    width = value;
                }
                if let Some(value) = relative_size(holder, "sizeRelV", "pctHeight", page) {
                    height = value;
                }
            }
            let items = self.graphic(
                data,
                Frame {
                    width,
                    height,
                    ..Frame::default()
                },
                scope,
            )?;
            if !items.is_empty() {
                let anchor = Anchor::parse(holder, scope, builder, width, height);
                self.add_floating(anchor, items, builder, pieces);
            }
        }
        Ok(())
    }

    fn add_inline(
        &self,
        items: Vec<OfficeLayoutItemDto>,
        width: f64,
        height: f64,
        characters: &CharacterStyle,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) {
        if items.is_empty() || !self.package.take_element() {
            return;
        }
        let font_size = characters.size.unwrap_or(11.0) * DIPS_PER_POINT;
        let position = builder.position();
        let fits_line = height <= font_size * 1.8 && position + width < builder.available();
        if fits_line && builder.target == TabTarget::Main && builder.pictures.is_empty() {
            // An icon in the text: draw it over a gap of its own width.
            let offset = (font_size * 1.25 - height) / 2.0;
            pieces.push(floating_block(
                items,
                builder.left + position,
                builder.before.max(0.0) + offset,
            ));
            let mut run = characters.run("\u{2003}", 1.0);
            run.text = filler(width + 2.0, run.font_size, None);
            builder.push(run);
            return;
        }
        if !builder.runs.is_empty() {
            self.flush_text(builder, pieces);
        }
        builder.pictures.push(Picture {
            items,
            width,
            height,
        });
    }

    fn add_floating(
        &self,
        anchor: Anchor,
        mut items: Vec<OfficeLayoutItemDto>,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) {
        let shift = |items: &mut [OfficeLayoutItemDto], x: f64, y: f64, behind: bool| {
            for item in items {
                item.x = round(item.x + x);
                item.y = round(item.y + y);
                item.behind_text = behind;
            }
        };
        match anchor.placement {
            Placement::Page {
                x,
                y,
                mirror,
                narrow,
            } => {
                shift(&mut items, x, y, anchor.behind);
                pieces.push(Piece::PageItems {
                    order: anchor.order,
                    items,
                    mirror,
                });
                match narrow {
                    Narrowing::None => {}
                    Narrowing::Sides(left, right) => pieces.push(Piece::Narrow {
                        left,
                        right,
                        mirrored: mirror != 0.0,
                    }),
                    Narrowing::Top(y) => pieces.push(Piece::StartBelow(y)),
                }
            }
            Placement::Text { x, y } => pieces.push(floating_block(items, x, y)),
            Placement::Block { x, y, height } => {
                shift(&mut items, x, y, false);
                pieces.push(Piece::Block {
                    block: OfficeBlockDto {
                        drawing: Some(Box::new(OfficeDrawingDto {
                            width: round(builder.width),
                            height: round(y + height),
                            items,
                            ..OfficeDrawingDto::default()
                        })),
                        ..OfficeBlockDto::default()
                    },
                    keep_next: false,
                });
            }
        }
    }

    /// Pictures and text boxes in the older VML markup.
    pub(super) fn vector_markup(
        &self,
        node: XmlNode<'_>,
        characters: &CharacterStyle,
        scope: &Scope<'_>,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        for shape in node.children().take(64) {
            if !matches!(
                shape.name(),
                "shape" | "rect" | "roundrect" | "group" | "oval"
            ) {
                continue;
            }
            let style = shape.attr("style").unwrap_or_default();
            let length = |name: &str| {
                let value = style.split(';').find_map(|entry| {
                    let (key, value) = entry.split_once(':')?;
                    key.trim()
                        .eq_ignore_ascii_case(name)
                        .then_some(value.trim())
                })?;
                css_length(value)
            };
            let (width, height) = (
                length("width").unwrap_or(0.0),
                length("height").unwrap_or(0.0),
            );
            if width < 1.0 || height < 1.0 {
                continue;
            }
            if let Some(picture) = shape.child("imagedata") {
                let relationship = picture
                    .prefixed_attr("id")
                    .or_else(|| picture.prefixed_attr("relid"))
                    .unwrap_or_default();
                let mut item = OfficeLayoutItemDto {
                    width: round(width),
                    height: round(height),
                    ..OfficeLayoutItemDto::default()
                };
                if self
                    .package
                    .attach_picture(scope.part, &relationship, &mut item)
                {
                    self.add_inline(vec![item], width, height, characters, builder, pieces);
                }
            } else if let Some(text) = shape.path(&["textbox", "txbxContent"]) {
                if scope.depth >= MAX_NESTING {
                    continue;
                }
                let inner = Scope {
                    width: (width - 19.2).max(16.0),
                    page: None,
                    origin: None,
                    table: None,
                    color: None,
                    depth: scope.depth + 1,
                    ..*scope
                };
                let (blocks, _) = self.container(text, &inner)?;
                if blocks.is_empty() {
                    continue;
                }
                let color = |name: &str| {
                    shape
                        .attr(name)
                        .and_then(|value| Color::from_hex(value.split_whitespace().next()?))
                        .map(Color::hex)
                };
                let has_line = shape.flag("stroked") != Some(false);
                let item = OfficeLayoutItemDto {
                    kind: "shape".to_string(),
                    width: round(width),
                    height: round(height),
                    fill_color: color("fillcolor"),
                    stroke_color: has_line
                        .then(|| color("strokecolor").unwrap_or_else(|| Color::BLACK.hex())),
                    stroke_width: if has_line { 1.0 } else { 0.0 },
                    blocks,
                    inset: Some([9.6, 4.8, 9.6, 4.8]),
                    ..OfficeLayoutItemDto::default()
                };
                self.add_inline(vec![item], width, height, characters, builder, pieces);
            }
        }
        Ok(())
    }
}

/// Items over the text that follows, without taking room of their own.
fn floating_block(mut items: Vec<OfficeLayoutItemDto>, x: f64, y: f64) -> Piece {
    for (index, item) in items.iter_mut().enumerate() {
        item.x = round(item.x + x);
        item.y = round(item.y + y);
        item.z_index = index;
    }
    Piece::Block {
        block: OfficeBlockDto {
            drawing: Some(Box::new(OfficeDrawingDto {
                items,
                ..OfficeDrawingDto::default()
            })),
            ..OfficeBlockDto::default()
        },
        keep_next: true,
    }
}

fn css_length(value: &str) -> Option<f64> {
    let split = value
        .find(|ch: char| ch.is_ascii_alphabetic() || ch == '%')
        .unwrap_or(value.len());
    let number = value[..split].trim().parse::<f64>().ok()?;
    let factor = match value[split..].trim() {
        "pt" => DIPS_PER_POINT,
        "in" => 96.0,
        "cm" => 96.0 / 2.54,
        "mm" => 9.6 / 2.54,
        "px" | "" => 1.0,
        _ => return None,
    };
    Some((number * factor).clamp(-10_000.0, 10_000.0))
}

/// The width or height of a floating object given as a share of the page.
fn relative_size(
    holder: XmlNode<'_>,
    element: &str,
    share: &str,
    page: PageGeometry,
) -> Option<f64> {
    let node = holder.child(element)?;
    let share = node.child(share)?.text().trim().parse::<f64>().ok()? / 100_000.0;
    if share <= 0.0 {
        return None;
    }
    let horizontal = element == "sizeRelH";
    let whole = match (node.attr("relativeFrom").as_deref(), horizontal) {
        (Some("page"), true) => page.width,
        (Some("page"), false) => page.height,
        (Some("leftMargin" | "insideMargin"), _) => page.margins[0],
        (Some("rightMargin" | "outsideMargin"), _) => page.margins[2],
        (Some("topMargin"), _) => page.margins[1],
        (Some("bottomMargin"), _) => page.margins[3],
        (_, true) => page.text_width(),
        (_, false) => page.text_height(),
    };
    Some((whole * share).clamp(1.0, 10_000.0))
}

enum Narrowing {
    None,
    Sides(f64, f64),
    Top(f64),
}

enum Placement {
    /// At a fixed place on the page.
    Page {
        x: f64,
        y: f64,
        /// How far the object moves sideways on a left-hand page.
        mirror: f64,
        narrow: Narrowing,
    },
    /// Over the text, relative to the paragraph.
    Text { x: f64, y: f64 },
    /// In the flow with room of its own.
    Block { x: f64, y: f64, height: f64 },
}

struct Anchor {
    placement: Placement,
    behind: bool,
    order: f64,
}

impl Anchor {
    fn parse(
        node: XmlNode<'_>,
        scope: &Scope<'_>,
        builder: &ParagraphBuilder<'_>,
        width: f64,
        height: f64,
    ) -> Self {
        let behind = node.flag("behindDoc") == Some(true);
        let order = node.number("relativeHeight").unwrap_or(0.0);
        let wrap = node
            .children()
            .map(XmlNode::name)
            .find(|name| name.starts_with("wrap"))
            .unwrap_or("wrapNone");
        // Word also marks wrapped pictures as being behind the text.
        let wraps = wrap != "wrapNone";
        let distance = |name: &str| node.number(name).unwrap_or(0.0) / OFFICE_EMUS_PER_DIP;
        let horizontal = anchor_position(node, "positionH");
        let vertical = anchor_position(node, "positionV");
        let vertical_base = vertical
            .and_then(|node| node.attr("relativeFrom"))
            .unwrap_or_default();

        let Some(page) = scope.page else {
            // Cells and text boxes only know their own width.
            let x = axis_position(horizontal, 0.0, scope.width, width, false);
            let y = axis_position(vertical, 0.0, height, height, false).max(0.0);
            let x = x.clamp(-width, scope.width);
            let placement = if wraps {
                Placement::Block { x, y, height }
            } else {
                Placement::Text { x, y }
            };
            return Self {
                placement,
                behind,
                order,
            };
        };
        let [left, top, right, bottom] = page.margins;
        let horizontal_base = horizontal.and_then(|node| node.attr("relativeFrom"));
        let place = |left_hand: bool| {
            let [left, _, right, _] = page.on_side(left_hand).margins;
            let (start, length) = match (horizontal_base.as_deref(), left_hand) {
                (Some("page"), _) => (0.0, page.width),
                (Some("leftMargin"), _)
                | (Some("insideMargin"), false)
                | (Some("outsideMargin"), true) => (0.0, left),
                (Some("rightMargin" | "outsideMargin" | "insideMargin"), _) => {
                    (page.width - right, right)
                }
                (Some("character"), _) => {
                    (left + builder.left + builder.position(), page.text_width())
                }
                _ => (left, page.text_width()),
            };
            axis_position(horizontal, start, length, width, left_hand)
        };
        let x = place(page.left_hand);
        let mirror = place(!page.left_hand) - x;
        let absolute = match vertical_base.as_ref() {
            "page" => Some((0.0, page.height)),
            "margin" => Some((top, page.text_height())),
            "topMargin" | "insideMargin" => Some((0.0, top)),
            "bottomMargin" | "outsideMargin" => Some((page.height - bottom, bottom)),
            _ => scope.origin.map(|origin| (origin, height)),
        };
        let Some((start, length)) = absolute else {
            let y = axis_position(vertical, 0.0, height, height, false);
            let x = x - left;
            let beside_text = x + width <= 2.0 || x >= page.text_width() - 2.0;
            let placement = if wraps && !beside_text {
                Placement::Block {
                    x,
                    y: y.max(0.0) + distance("distT"),
                    height: height + distance("distB"),
                }
            } else {
                Placement::Text { x, y }
            };
            return Self {
                placement,
                behind,
                order,
            };
        };
        let y = axis_position(vertical, start, length, height, false);
        let text_right = page.width - right;
        let (from, to) = wrap_extent(node.child(wrap));
        let (wrap_left, wrap_right) = (x + width * from, x + width * to);
        let overlaps = wrap_right > left + 2.0
            && wrap_left < text_right - 2.0
            && y + height > top + 2.0
            && y < page.height - bottom - 2.0;
        let mut narrow = Narrowing::None;
        if wraps && overlaps && scope.origin.is_none() {
            let is_tall = height > page.text_height() * 0.4;
            let is_wide =
                wrap_right - wrap_left > page.text_width() * 0.6 || wrap == "wrapTopAndBottom";
            if is_tall && !is_wide {
                let center = (wrap_left + wrap_right) / 2.0;
                narrow = if center < page.width / 2.0 {
                    Narrowing::Sides(wrap_right + distance("distR").max(6.0) - left, 0.0)
                } else {
                    Narrowing::Sides(0.0, text_right - wrap_left + distance("distL").max(6.0))
                };
            } else if is_wide && y < top + page.text_height() * 0.4 {
                narrow = Narrowing::Top(y + height + distance("distB"));
            } else if !is_wide {
                // Text would run into a small object, so give it a line of its own.
                return Self {
                    placement: Placement::Block {
                        x: x - left,
                        y: 0.0,
                        height: height + distance("distB"),
                    },
                    behind,
                    order,
                };
            }
        }
        Self {
            placement: Placement::Page {
                x,
                y,
                mirror,
                narrow,
            },
            behind,
            order,
        }
    }
}

/// Positions given as a share of the page come with a fallback for older versions of Word.
fn anchor_position<'t>(node: XmlNode<'t>, name: &str) -> Option<XmlNode<'t>> {
    node.child(name).or_else(|| {
        node.children()
            .filter(|child| child.is("AlternateContent"))
            .filter_map(|child| alternate_content(child, |namespace| namespace == "wp14"))
            .find_map(|branch| branch.child(name))
    })
}

/// The part of an object's width that text keeps clear of, from its wrapping outline.
fn wrap_extent(wrap: Option<XmlNode<'_>>) -> (f64, f64) {
    const OUTLINE_UNITS: f64 = 21_600.0;
    let outline = wrap.and_then(|node| node.child("wrapPolygon"));
    let (from, to) = outline
        .into_iter()
        .flat_map(XmlNode::children)
        .filter_map(|point| point.number("x"))
        .map(|x| (x / OUTLINE_UNITS).clamp(0.0, 1.0))
        .fold((1.0_f64, 0.0_f64), |(from, to), x| (from.min(x), to.max(x)));
    if to > from {
        (from, to)
    } else {
        (0.0, 1.0)
    }
}

/// The start of an object of this size along one axis. Inside and outside change places on a
/// left-hand page.
fn axis_position(
    node: Option<XmlNode<'_>>,
    start: f64,
    length: f64,
    size: f64,
    left_hand: bool,
) -> f64 {
    let Some(node) = node else {
        return start;
    };
    let text = |name: &str| node.child(name).map(XmlNode::text);
    if let Some(align) = text("align") {
        return match (align.trim(), left_hand) {
            ("center", _) => start + (length - size) / 2.0,
            ("right" | "bottom", _) | ("outside", false) | ("inside", true) => {
                start + length - size
            }
            _ => start,
        };
    }
    let number = |name: &str| text(name)?.trim().parse::<f64>().ok();
    if let Some(share) = number("pctPosHOffset").or_else(|| number("pctPosVOffset")) {
        return start + length * share / 100_000.0;
    }
    let offset = number("posOffset")
        .filter(|value| value.is_finite())
        .unwrap_or(0.0);
    start + (offset / OFFICE_EMUS_PER_DIP).clamp(-20_000.0, 20_000.0)
}
