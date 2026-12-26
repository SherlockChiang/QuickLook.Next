//! DrawingML shape trees as positioned layout items: shapes, pictures, groups, tables and charts.
use std::collections::BTreeMap;

use super::super::types::{
    OfficeBlockDto, OfficeBorderDto, OfficeBordersDto, OfficeLayoutItemDto, OfficeTableCellDto,
    OfficeTableDto, OfficeTableRowDto,
};
use super::super::{OfficeContext, OfficeResult, OFFICE_EMUS_PER_DIP};
use super::chart;
use super::drawing_text::{text_blocks, CharacterStyle, ListStyle, TextOptions};
use super::geometry::{outline, round, text_inset, Outline};
use super::package::{alternate_content, Package};
use super::theme::{Color, Fill, Line, Palette, PictureFill};
use super::xml::{XmlNode, XmlTree};

const MAX_GROUP_DEPTH: usize = 16;
const MAX_TABLE_COLUMNS: usize = 64;
const MAX_TABLE_ROWS: usize = 200;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub(super) struct Frame {
    pub(super) x: f64,
    pub(super) y: f64,
    pub(super) width: f64,
    pub(super) height: f64,
    pub(super) rotation: f64,
    pub(super) flip_horizontal: bool,
    pub(super) flip_vertical: bool,
}

impl Frame {
    /// The position in an `xfrm`, in device-independent pixels.
    pub(super) fn parse(node: XmlNode<'_>) -> Option<Self> {
        let offset = node.child("off")?;
        let extent = node.child("ext")?;
        Some(Self {
            x: offset.number("x")? / OFFICE_EMUS_PER_DIP,
            y: offset.number("y")? / OFFICE_EMUS_PER_DIP,
            width: (extent.number("cx")? / OFFICE_EMUS_PER_DIP).max(0.0),
            height: (extent.number("cy")? / OFFICE_EMUS_PER_DIP).max(0.0),
            rotation: node.number("rot").unwrap_or(0.0) / 60_000.0,
            flip_horizontal: node.flag("flipH") == Some(true),
            flip_vertical: node.flag("flipV") == Some(true),
        })
    }

    fn item(&self, kind: &str) -> OfficeLayoutItemDto {
        OfficeLayoutItemDto {
            kind: kind.to_string(),
            x: round(self.x),
            y: round(self.y),
            width: round(self.width),
            height: round(self.height),
            rotation: round(self.rotation.rem_euclid(360.0)),
            flip_horizontal: self.flip_horizontal,
            flip_vertical: self.flip_vertical,
            ..OfficeLayoutItemDto::default()
        }
    }

    fn is_usable(&self) -> bool {
        const LIMIT: f64 = 100_000.0;
        [self.x, self.y, self.width, self.height]
            .iter()
            .all(|value| value.is_finite() && value.abs() < LIMIT)
            && (self.width > 0.0 || self.height > 0.0)
    }
}

/// A group's frame and the coordinate space of its children.
#[derive(Clone, Copy, Debug)]
pub(super) struct Group {
    pub(super) frame: Frame,
    pub(super) child_x: f64,
    pub(super) child_y: f64,
    pub(super) child_width: f64,
    pub(super) child_height: f64,
}

impl Group {
    fn parse(properties: XmlNode<'_>) -> Option<Self> {
        let transform = properties.child("xfrm")?;
        let frame = Frame::parse(transform)?;
        let offset = transform.child("chOff");
        let extent = transform.child("chExt");
        let value = |node: Option<XmlNode<'_>>, name: &str, default: f64| {
            node.and_then(|node| node.number(name))
                .map_or(default, |value| value / OFFICE_EMUS_PER_DIP)
        };
        Some(Self {
            frame,
            child_x: value(offset, "x", frame.x),
            child_y: value(offset, "y", frame.y),
            child_width: value(extent, "cx", frame.width),
            child_height: value(extent, "cy", frame.height),
        })
    }

    fn place(&self, child: Frame) -> Frame {
        let scale = |outer: f64, inner: f64| if inner > 0.0 { outer / inner } else { 1.0 };
        let scale_x = scale(self.frame.width, self.child_width);
        let scale_y = scale(self.frame.height, self.child_height);
        let mut center_x = (child.x + child.width / 2.0 - self.child_x) * scale_x;
        let mut center_y = (child.y + child.height / 2.0 - self.child_y) * scale_y;
        // A child on its side stretches along the group's other axis.
        let on_side = (45.0..135.0).contains(&child.rotation.rem_euclid(180.0));
        let (width, height) = if on_side {
            (child.width * scale_y, child.height * scale_x)
        } else {
            (child.width * scale_x, child.height * scale_y)
        };
        if self.frame.flip_horizontal {
            center_x = self.frame.width - center_x;
        }
        if self.frame.flip_vertical {
            center_y = self.frame.height - center_y;
        }
        let mirrored = self.frame.flip_horizontal != self.frame.flip_vertical;
        let (sin, cos) = self.frame.rotation.to_radians().sin_cos();
        let (dx, dy) = (
            center_x - self.frame.width / 2.0,
            center_y - self.frame.height / 2.0,
        );
        Frame {
            x: self.frame.x + self.frame.width / 2.0 + dx * cos - dy * sin - width / 2.0,
            y: self.frame.y + self.frame.height / 2.0 + dx * sin + dy * cos - height / 2.0,
            width,
            height,
            rotation: self.frame.rotation
                + if mirrored {
                    -child.rotation
                } else {
                    child.rotation
                },
            flip_horizontal: child.flip_horizontal != self.frame.flip_horizontal,
            flip_vertical: child.flip_vertical != self.frame.flip_vertical,
        }
    }
}

/// What a slide's placeholders inherit from.
pub(super) struct Placeholders<'a> {
    pub(super) layout: Option<XmlNode<'a>>,
    pub(super) master: Option<XmlNode<'a>>,
    pub(super) title_text: ListStyle,
    pub(super) body_text: ListStyle,
    pub(super) other_text: ListStyle,
    pub(super) page_width: f64,
    pub(super) page_height: f64,
}

#[derive(Clone, Copy, PartialEq)]
enum PlaceholderFamily {
    Title,
    Body,
    Other,
}

fn placeholder_family(kind: &str) -> PlaceholderFamily {
    match kind {
        "title" | "ctrTitle" | "vertTitle" => PlaceholderFamily::Title,
        "dt" | "ftr" | "sldNum" | "hdr" => PlaceholderFamily::Other,
        _ => PlaceholderFamily::Body,
    }
}

fn placeholder_node(shape: XmlNode<'_>) -> Option<XmlNode<'_>> {
    shape
        .any_child(&["nvSpPr", "nvPicPr", "nvGraphicFramePr", "nvCxnSpPr"])?
        .path(&["nvPr", "ph"])
}

impl<'a> Placeholders<'a> {
    /// The placeholder's type and the shapes it inherits from, nearest first.
    fn resolve(&self, node: XmlNode<'_>) -> (String, Vec<XmlNode<'a>>) {
        let shapes = |tree: Option<XmlNode<'a>>| {
            tree.into_iter()
                .flat_map(XmlNode::children)
                .filter_map(|shape| Some((shape, placeholder_node(shape)?)))
                .collect::<Vec<_>>()
        };
        let kind_of = |node: XmlNode<'_>| {
            node.attr("type")
                .filter(|kind| !kind.trim().is_empty())
                .map(|kind| kind.into_owned())
        };
        let index_of = |node: XmlNode<'_>| node.number("idx").unwrap_or(0.0) as u32;
        let mut kind = kind_of(node);

        let layout = shapes(self.layout);
        let from_layout = layout
            .iter()
            .find(|(_, candidate)| {
                index_of(*candidate) == index_of(node)
                    && (node.attr("idx").is_some() || kind.is_none() || kind_of(*candidate) == kind)
            })
            .or_else(|| {
                layout.iter().find(|(_, candidate)| {
                    kind.is_some()
                        && kind_of(*candidate)
                            .zip(kind.as_deref())
                            .is_some_and(|(left, right)| {
                                placeholder_family(&left) == placeholder_family(right)
                                    && (left == right
                                        || placeholder_family(right) == PlaceholderFamily::Title)
                            })
                })
            });
        if let Some((_, candidate)) = from_layout {
            kind = kind.or_else(|| kind_of(*candidate));
        }

        let master = shapes(self.master);
        let from_master = match kind.as_deref() {
            Some(kind) => master
                .iter()
                .find(|(_, candidate)| kind_of(*candidate).as_deref() == Some(kind))
                .or_else(|| {
                    master.iter().find(|(_, candidate)| {
                        placeholder_family(kind) != PlaceholderFamily::Other
                            && placeholder_family(kind_of(*candidate).as_deref().unwrap_or("body"))
                                == placeholder_family(kind)
                    })
                }),
            // Files that leave every type out can only be matched by index.
            None => master
                .iter()
                .find(|(_, candidate)| index_of(*candidate) == index_of(node)),
        };
        if let Some((_, candidate)) = from_master {
            kind = kind.or_else(|| kind_of(*candidate));
        }
        (
            kind.unwrap_or_else(|| "obj".to_string()),
            from_layout
                .into_iter()
                .chain(from_master)
                .map(|(shape, _)| *shape)
                .collect(),
        )
    }

    fn default_frame(&self, kind: &str) -> Option<Frame> {
        let (y, height) = match placeholder_family(kind) {
            PlaceholderFamily::Title => (0.05, 0.2),
            PlaceholderFamily::Body => (0.28, 0.64),
            PlaceholderFamily::Other => return None,
        };
        Some(Frame {
            x: self.page_width * 0.05,
            y: self.page_height * y,
            width: self.page_width * 0.9,
            height: self.page_height * height,
            ..Frame::default()
        })
    }
}

/// Converts the text of a Word text box, whose content is ordinary document markup. Takes the
/// width for the text and the colour the shape's style gives it.
pub(super) type DocumentText<'a> =
    dyn Fn(XmlNode<'_>, f64, Option<Color>) -> Vec<OfficeBlockDto> + 'a;

#[derive(Clone, Copy)]
pub(super) struct DrawingContext<'a> {
    pub(super) office: &'a OfficeContext,
    pub(super) package: &'a Package,
    /// Charts and diagrams by part name.
    pub(super) parts: &'a BTreeMap<String, XmlTree<'a>>,
    /// The part whose relationships the shapes use.
    pub(super) part: &'a str,
    pub(super) palette: Palette<'a>,
    pub(super) shape_text: &'a ListStyle,
    pub(super) placeholders: Option<&'a Placeholders<'a>>,
    /// Masters and layouts only contribute the shapes around their placeholders.
    pub(super) skip_placeholders: bool,
    pub(super) table_styles: Option<XmlNode<'a>>,
    pub(super) document_text: Option<&'a DocumentText<'a>>,
    pub(super) slide_number: Option<usize>,
}

fn is_drawable(node: XmlNode<'_>) -> bool {
    matches!(
        node.name(),
        "sp" | "wsp" | "cxnSp" | "pic" | "grpSp" | "wgp" | "graphicFrame"
    )
}

impl<'a> DrawingContext<'a> {
    pub(super) fn add_tree(
        &self,
        tree: XmlNode<'_>,
        items: &mut Vec<OfficeLayoutItemDto>,
    ) -> OfficeResult<()> {
        self.add_children(tree, &[], items)
    }

    fn add_children(
        &self,
        parent: XmlNode<'_>,
        groups: &[Group],
        items: &mut Vec<OfficeLayoutItemDto>,
    ) -> OfficeResult<()> {
        for node in parent.children() {
            self.office.check_cancelled()?;
            self.add_node(node, groups, items)?;
        }
        Ok(())
    }

    /// Adds one drawing object. `groups` runs from the outermost group inwards.
    pub(super) fn add_node(
        &self,
        node: XmlNode<'_>,
        groups: &[Group],
        items: &mut Vec<OfficeLayoutItemDto>,
    ) -> OfficeResult<()> {
        if node.is("AlternateContent") {
            // Word writes its shapes in the choice; PowerPoint keeps a picture in the fallback.
            let in_document = self.document_text.is_some();
            let branch = alternate_content(node, |requires| {
                in_document && matches!(requires, "wps" | "wpg" | "wpc")
            })
            .filter(|branch| branch.children().any(is_drawable))
            .or_else(|| node.child("Choice"));
            return match branch {
                Some(branch) => self.add_children(branch, groups, items),
                None => Ok(()),
            };
        }
        if !is_drawable(node) || is_hidden(node) || !self.package.take_element() {
            return Ok(());
        }
        match node.name() {
            "pic" => self.add_picture(node, groups, items),
            "grpSp" | "wgp" => {
                if groups.len() >= MAX_GROUP_DEPTH {
                    return Ok(());
                }
                let mut nested = groups.to_vec();
                nested.extend(node.child("grpSpPr").and_then(Group::parse));
                self.add_children(node, &nested, items)?;
            }
            "graphicFrame" => self.add_graphic_frame(node, groups, items)?,
            _ => self.add_shape(node, groups, items),
        }
        Ok(())
    }

    fn placed(groups: &[Group], frame: Frame) -> Option<Frame> {
        let frame = groups
            .iter()
            .rev()
            .fold(frame, |frame, group| group.place(frame));
        frame.is_usable().then_some(frame)
    }

    fn add_picture(
        &self,
        node: XmlNode<'_>,
        groups: &[Group],
        items: &mut Vec<OfficeLayoutItemDto>,
    ) {
        let placeholder = placeholder_node(node);
        if self.skip_placeholders && placeholder.is_some() {
            return;
        }
        let inherited = placeholder
            .zip(self.placeholders)
            .map(|(node, placeholders)| placeholders.resolve(node).1)
            .unwrap_or_default();
        let Some(properties) = node.child("spPr") else {
            return;
        };
        let frame = inherited_frame(properties, &inherited);
        let Some(frame) = frame.and_then(|frame| Self::placed(groups, frame)) else {
            return;
        };
        let Some(picture) = node.child("blipFill").and_then(PictureFill::parse) else {
            return;
        };
        let line = properties
            .child("ln")
            .map(|line| self.palette.line(line))
            .unwrap_or_default();
        let outline = outline(properties, frame.width, frame.height).unwrap_or(Outline::Rectangle);
        let mut item = frame.item("image");
        apply_outline(&mut item, &outline);
        apply_line(&mut item, &line);
        self.push_picture(item, &picture, items);
    }

    fn push_picture(
        &self,
        mut item: OfficeLayoutItemDto,
        picture: &PictureFill,
        items: &mut Vec<OfficeLayoutItemDto>,
    ) {
        if self
            .package
            .attach_picture(self.part, &picture.relationship, &mut item)
        {
            item.crop = picture
                .crop
                .map(|crop| crop.map(|edge| (edge * 1e4).round() / 1e4));
            item.opacity = picture.opacity;
            push_item(items, item);
        }
    }

    fn add_shape(&self, node: XmlNode<'_>, groups: &[Group], items: &mut Vec<OfficeLayoutItemDto>) {
        let placeholder = placeholder_node(node);
        if self.skip_placeholders && placeholder.is_some() {
            return;
        }
        let (kind, inherited) = match placeholder.zip(self.placeholders) {
            Some((node, placeholders)) => {
                let (kind, inherited) = placeholders.resolve(node);
                (Some(kind), inherited)
            }
            None => (None, Vec::new()),
        };
        let Some(properties) = node.child("spPr") else {
            return;
        };
        let style = node.child("style");
        let inherited_properties = inherited
            .iter()
            .filter_map(|shape| shape.child("spPr"))
            .collect::<Vec<_>>();
        let is_connector = node.is("cxnSp");

        let fill = std::iter::once(properties)
            .chain(inherited_properties.iter().copied())
            .find_map(|properties| self.palette.fill_in(properties))
            .or_else(|| {
                let reference = style?.child("fillRef")?;
                self.palette.styled_fill(reference)
            })
            .filter(|_| !is_connector)
            .unwrap_or(Fill::None);
        let line = std::iter::once(properties)
            .chain(inherited_properties.iter().copied())
            .filter_map(|properties| properties.child("ln"))
            .map(|line| self.palette.line(line))
            .reduce(Line::or)
            .unwrap_or_default()
            .or(style
                .and_then(|style| style.child("lnRef"))
                .and_then(|reference| self.palette.styled_line(reference))
                .unwrap_or_default());

        let frame = inherited_frame(properties, &inherited)
            .or_else(|| self.placeholders?.default_frame(kind.as_deref()?));
        let Some(frame) = frame.and_then(|frame| Self::placed(groups, frame)) else {
            return;
        };
        let blocks = self.shape_blocks(node, style, kind.as_deref(), &inherited, frame);
        let outline = std::iter::once(properties)
            .chain(inherited_properties.iter().copied())
            .find_map(|properties| outline(properties, frame.width, frame.height))
            .unwrap_or(Outline::Rectangle);

        let mut item = frame.item("shape");
        item.placeholder_type = kind;
        let has_line = line.is_visible();
        apply_outline(&mut item, &outline);
        if let Outline::Path { open: true, .. } | Outline::Line = outline {
            if !has_line {
                return;
            }
        } else {
            match &fill {
                Fill::Solid(color) => item.fill_color = Some(color.hex()),
                Fill::Gradient { .. } => item.gradient = fill.gradient(),
                Fill::Picture(picture) => {
                    let mut background = frame.item("image");
                    apply_outline(&mut background, &outline);
                    self.push_picture(background, picture, items);
                }
                Fill::None => {}
            }
        }
        apply_line(&mut item, &line);
        if let Some((blocks, body)) = blocks {
            self.apply_text(&mut item, blocks, &body, node, &inherited, frame);
        }
        if has_line
            || item.fill_color.is_some()
            || item.gradient.is_some()
            || !item.blocks.is_empty()
        {
            let arrows = arrow_heads(&item, &outline, &line);
            push_item(items, item);
            for arrow in arrows {
                push_item(items, arrow);
            }
        }
    }

    /// The shape's text and the `bodyPr` chain that positions it, nearest first.
    fn shape_blocks<'n>(
        &self,
        node: XmlNode<'n>,
        style: Option<XmlNode<'_>>,
        kind: Option<&str>,
        inherited: &[XmlNode<'n>],
        frame: Frame,
    ) -> Option<(Vec<OfficeBlockDto>, Vec<XmlNode<'n>>)>
    where
        'a: 'n,
    {
        if let (Some(convert), Some(content)) =
            (self.document_text, node.path(&["txbx", "txbxContent"]))
        {
            let body = node.child("bodyPr").into_iter().collect::<Vec<_>>();
            let margin = |name: &str| {
                let own = body.first().and_then(|body| body.number(name));
                own.unwrap_or(91_440.0) / OFFICE_EMUS_PER_DIP
            };
            let color = style
                .and_then(|style| style.child("fontRef"))
                .and_then(|reference| self.palette.color_in(reference));
            let width = (frame.width - margin("lIns") - margin("rIns")).max(16.0);
            let blocks = convert(content, width, color);
            return (!blocks.is_empty()).then_some((blocks, body));
        }
        let text = node.child("txBody")?;
        let mut styles = match (kind, self.placeholders) {
            (Some(kind), Some(placeholders)) => match placeholder_family(kind) {
                PlaceholderFamily::Title => placeholders.title_text.clone(),
                PlaceholderFamily::Body => placeholders.body_text.clone(),
                PlaceholderFamily::Other => placeholders.other_text.clone(),
            },
            _ => self.shape_text.clone(),
        };
        let bodies = inherited
            .iter()
            .filter_map(|shape| shape.child("txBody"))
            .collect::<Vec<_>>();
        for body in bodies.iter().rev() {
            if let Some(list) = body.child("lstStyle") {
                styles.overlay(&ListStyle::parse(list, self.palette));
            }
        }
        if let Some(reference) = style.and_then(|style| style.child("fontRef")) {
            let token = match reference.attr("idx").as_deref() {
                Some("major") => "+mj-lt",
                _ => "+mn-lt",
            };
            styles.overlay_characters(&CharacterStyle {
                color: self.palette.color_in(reference),
                latin: self.palette.theme.font(token, ""),
                ..CharacterStyle::default()
            });
        }
        if let Some(list) = text.child("lstStyle") {
            styles.overlay(&ListStyle::parse(list, self.palette));
        }

        let properties = text.child("bodyPr");
        let fit = properties.and_then(|body| body.child("normAutofit"));
        let share = |name| {
            fit.and_then(|fit| fit.number(name))
                .map_or(0.0, |value| value / 100_000.0)
        };
        let font_scale = share("fontScale");
        let blocks = text_blocks(
            self.package,
            text,
            &styles,
            self.palette,
            TextOptions {
                font_scale: if font_scale > 0.0 {
                    font_scale.clamp(0.1, 1.0)
                } else {
                    1.0
                },
                line_reduction: share("lnSpcReduction").clamp(0.0, 0.5),
                slide_number: self.slide_number,
            },
        );
        let chain = properties
            .into_iter()
            .chain(bodies.iter().filter_map(|body| body.child("bodyPr")))
            .collect();
        (!blocks.is_empty()).then_some((blocks, chain))
    }

    fn apply_text(
        &self,
        item: &mut OfficeLayoutItemDto,
        blocks: Vec<OfficeBlockDto>,
        body: &[XmlNode<'_>],
        node: XmlNode<'_>,
        inherited: &[XmlNode<'_>],
        frame: Frame,
    ) {
        let attribute = |name: &str| body.iter().find_map(|node| node.attr(name));
        let margin = |name: &str, default: f64| {
            body.iter()
                .find_map(|node| node.number(name))
                .unwrap_or(default)
                / OFFICE_EMUS_PER_DIP
        };
        let shape_inset = std::iter::once(node)
            .chain(inherited.iter().copied())
            .filter_map(|shape| shape.child("spPr"))
            .map(text_inset)
            .find(|inset| inset.iter().any(|edge| *edge > 0.0))
            .unwrap_or_default();
        item.inset = Some([
            round(margin("lIns", 91_440.0) + shape_inset[0] * frame.width),
            round(margin("tIns", 45_720.0) + shape_inset[1] * frame.height),
            round(margin("rIns", 91_440.0) + shape_inset[2] * frame.width),
            round(margin("bIns", 45_720.0) + shape_inset[3] * frame.height),
        ]);
        item.vertical_alignment = attribute("anchor").and_then(|anchor| match anchor.as_ref() {
            "ctr" => Some("center"),
            "b" => Some("bottom"),
            _ => None,
        });
        item.text_direction = attribute("vert").and_then(|direction| match direction.as_ref() {
            "vert" => Some("clockwise"),
            "vert270" => Some("counterclockwise"),
            "eaVert" | "wordArtVert" | "mongolianVert" | "wordArtVertRtl" => Some("stacked"),
            _ => None,
        });
        item.no_wrap = attribute("wrap").as_deref() == Some("none");
        item.blocks = blocks;
    }

    fn add_graphic_frame(
        &self,
        node: XmlNode<'_>,
        groups: &[Group],
        items: &mut Vec<OfficeLayoutItemDto>,
    ) -> OfficeResult<()> {
        let own = node.child("xfrm").and_then(Frame::parse);
        let frame = own.or_else(|| {
            let (_, inherited) = self.placeholders?.resolve(placeholder_node(node)?);
            inherited
                .iter()
                .find_map(|shape| Frame::parse(shape.path(&["spPr", "xfrm"])?))
        });
        let Some(frame) = frame.and_then(|frame| Self::placed(groups, frame)) else {
            return Ok(());
        };
        let Some(data) = node.path(&["graphic", "graphicData"]) else {
            return Ok(());
        };
        self.add_graphic(data, frame, items)
    }

    /// Adds the table, chart, diagram or embedded picture of a `graphicData`.
    pub(super) fn add_graphic(
        &self,
        data: XmlNode<'_>,
        frame: Frame,
        items: &mut Vec<OfficeLayoutItemDto>,
    ) -> OfficeResult<()> {
        for child in data.children() {
            match child.name() {
                "tbl" => {
                    let mut item = frame.item("table");
                    item.blocks = vec![OfficeBlockDto {
                        table: Some(Box::new(self.table(child, frame))),
                        ..OfficeBlockDto::default()
                    }];
                    push_item(items, item);
                }
                "chart" => {
                    let chart = child
                        .prefixed_attr("id")
                        .and_then(|id| self.package.target(self.part, &id))
                        .and_then(|part| self.parts.get(part));
                    if let Some(chart) = chart {
                        for item in chart::render(chart.root(), self.palette, frame) {
                            if !self.package.take_element() {
                                break;
                            }
                            push_item(items, item);
                        }
                    }
                }
                "relIds" => {
                    // PowerPoint and Word save the finished shapes of a diagram in a part of its own.
                    let drawing = child
                        .prefixed_attr("dm")
                        .and_then(|id| self.package.target(self.part, &id))
                        .and_then(diagram_drawing_part)
                        .and_then(|part| Some((self.parts.get_key_value(&part)?, part)));
                    if let Some(((part, tree), _)) = drawing {
                        let nested = Self {
                            part,
                            placeholders: None,
                            document_text: None,
                            ..*self
                        };
                        let group = Group {
                            frame,
                            child_x: 0.0,
                            child_y: 0.0,
                            child_width: frame.width,
                            child_height: frame.height,
                        };
                        if let Some(shapes) = tree.root().child("spTree") {
                            nested.add_children(shapes, &[group], items)?;
                        }
                    }
                }
                "oleObj" | "AlternateContent" | "Fallback" | "Choice" => {
                    let picture = child
                        .descendant("pic")
                        .and_then(|picture| picture.child("blipFill"))
                        .and_then(PictureFill::parse);
                    if let Some(picture) = picture {
                        self.push_picture(frame.item("image"), &picture, items);
                    }
                }
                "wsp" | "wgp" | "pic" => {
                    let properties = if child.is("wgp") { "grpSpPr" } else { "spPr" };
                    let own = child
                        .path(&[properties, "xfrm"])
                        .and_then(Frame::parse)
                        .filter(Frame::is_usable);
                    match own {
                        // Word places and sizes the object from outside.
                        Some(own) => {
                            let group = Group {
                                frame,
                                child_x: own.x,
                                child_y: own.y,
                                child_width: own.width,
                                child_height: own.height,
                            };
                            self.add_node(child, &[group], items)?;
                        }
                        None => {
                            let picture = child.child("blipFill").and_then(PictureFill::parse);
                            if let Some(picture) = picture {
                                self.push_picture(frame.item("image"), &picture, items);
                            }
                        }
                    }
                }
                "wpc" => {
                    let group = Group {
                        frame,
                        child_x: 0.0,
                        child_y: 0.0,
                        child_width: frame.width,
                        child_height: frame.height,
                    };
                    self.add_children(child, &[group], items)?;
                }
                _ => {}
            }
        }
        Ok(())
    }

    fn table(&self, node: XmlNode<'_>, frame: Frame) -> OfficeTableDto {
        let mut widths = node
            .child("tblGrid")
            .into_iter()
            .flat_map(XmlNode::children)
            .filter(|column| column.is("gridCol"))
            .map(|column| (column.number("w").unwrap_or(0.0) / OFFICE_EMUS_PER_DIP).max(1.0))
            .take(MAX_TABLE_COLUMNS)
            .collect::<Vec<_>>();
        let total: f64 = widths.iter().sum();
        if total > 0.0 && frame.width > 0.0 {
            // A resized group scales its table too.
            for width in &mut widths {
                *width = round(*width * frame.width / total);
            }
        }
        let properties = node.child("tblPr");
        let style = TableStyle::resolve(
            properties
                .and_then(|properties| properties.child("tableStyleId"))
                .map(XmlNode::text),
            self.table_styles,
            self.palette,
        );
        let flag = |name| properties.and_then(|node| node.flag(name)) == Some(true);
        let options = TableOptions {
            first_row: flag("firstRow"),
            last_row: flag("lastRow"),
            first_column: flag("firstCol"),
            last_column: flag("lastCol"),
            banded_rows: flag("bandRow"),
            banded_columns: flag("bandCol"),
        };
        let source_rows = node
            .children()
            .filter(|row| row.is("tr"))
            .take(MAX_TABLE_ROWS)
            .collect::<Vec<_>>();
        let row_count = source_rows.len();
        let rows = source_rows
            .into_iter()
            .enumerate()
            .map(|(row, node)| OfficeTableRowDto {
                min_height: round(node.number("h").unwrap_or(0.0) / OFFICE_EMUS_PER_DIP),
                cells: node
                    .children()
                    .filter(|cell| cell.is("tc"))
                    .take(widths.len())
                    .enumerate()
                    .filter(|(_, cell)| {
                        cell.flag("hMerge") != Some(true) && cell.flag("vMerge") != Some(true)
                    })
                    .map(|(column, cell)| {
                        let part = style.part(options, row, row_count, column, widths.len());
                        self.table_cell(cell, column, part)
                    })
                    .collect(),
            })
            .collect();
        OfficeTableDto {
            column_widths: widths,
            rows,
            ..OfficeTableDto::default()
        }
    }

    fn table_cell(
        &self,
        node: XmlNode<'_>,
        column: usize,
        style: TableCellStyle,
    ) -> OfficeTableCellDto {
        let properties = node.child("tcPr");
        let fill = properties
            .and_then(|properties| self.palette.fill_in(properties))
            .or(style.fill)
            .unwrap_or(Fill::None);
        let mut text = self.shape_text.clone();
        text.overlay_characters(&style.characters);
        if let Some(list) = node.path(&["txBody", "lstStyle"]) {
            text.overlay(&ListStyle::parse(list, self.palette));
        }
        let margin = |name, default: f64| {
            round(
                properties
                    .and_then(|properties| properties.number(name))
                    .unwrap_or(default)
                    / OFFICE_EMUS_PER_DIP,
            )
        };
        let mut borders = style.borders;
        for (border, name) in borders.iter_mut().zip(["lnL", "lnT", "lnR", "lnB"]) {
            if let Some(line) = properties.and_then(|properties| properties.child(name)) {
                *border = border_line(&self.palette.line(line));
            }
        }
        let span = |name| {
            node.number(name)
                .map_or(1, |span| (span.max(1.0) as usize).min(MAX_TABLE_ROWS))
        };
        OfficeTableCellDto {
            column,
            column_span: span("gridSpan"),
            row_span: span("rowSpan"),
            padding: [
                margin("marL", 91_440.0),
                margin("marT", 45_720.0),
                margin("marR", 91_440.0),
                margin("marB", 45_720.0),
            ],
            fill_color: fill.average().map(Color::hex),
            borders: borders.iter().any(Option::is_some).then_some(borders),
            vertical_alignment: properties
                .and_then(|properties| properties.attr("anchor"))
                .and_then(|anchor| match anchor.as_ref() {
                    "ctr" => Some("center"),
                    "b" => Some("bottom"),
                    _ => None,
                }),
            blocks: node
                .child("txBody")
                .map(|body| {
                    text_blocks(
                        self.package,
                        body,
                        &text,
                        self.palette,
                        TextOptions::default(),
                    )
                })
                .unwrap_or_default(),
        }
    }
}

pub(super) fn diagram_drawing_part(data_part: &str) -> Option<String> {
    let number = data_part
        .rsplit('/')
        .next()?
        .strip_prefix("data")?
        .strip_suffix(".xml")?;
    let directory = data_part.rsplit_once('/')?.0;
    Some(format!("{directory}/drawing{number}.xml"))
}

fn is_hidden(node: XmlNode<'_>) -> bool {
    node.children()
        .find(|child| child.name().starts_with("nv"))
        .and_then(|properties| properties.child("cNvPr"))
        .is_some_and(|properties| properties.flag("hidden") == Some(true))
}

fn inherited_frame(properties: XmlNode<'_>, inherited: &[XmlNode<'_>]) -> Option<Frame> {
    properties.child("xfrm").and_then(Frame::parse).or_else(|| {
        inherited
            .iter()
            .find_map(|shape| Frame::parse(shape.path(&["spPr", "xfrm"])?))
    })
}

fn push_item(items: &mut Vec<OfficeLayoutItemDto>, mut item: OfficeLayoutItemDto) {
    item.z_index = items.len();
    items.push(item);
}

fn apply_outline(item: &mut OfficeLayoutItemDto, outline: &Outline) {
    item.shape = match outline {
        Outline::Rectangle => None,
        Outline::Rounded(radius) => {
            item.corner_radius = round(*radius);
            None
        }
        Outline::Ellipse => Some("ellipse".to_string()),
        Outline::Line => Some("line".to_string()),
        Outline::Path { data, .. } => {
            item.path = Some(data.clone());
            Some("path".to_string())
        }
    };
}

fn apply_line(item: &mut OfficeLayoutItemDto, line: &Line) {
    if !line.is_visible() {
        return;
    }
    item.stroke_color = line.color.map(Color::hex);
    item.stroke_width = round(line.width.unwrap_or(1.0).clamp(0.5, 100.0));
    item.stroke_dash = line.dash;
}

/// Arrow heads of a line or connector as shapes in the same frame.
fn arrow_heads(
    item: &OfficeLayoutItemDto,
    outline: &Outline,
    line: &Line,
) -> Vec<OfficeLayoutItemDto> {
    let (w, h) = (item.width, item.height);
    let (start, end) = match outline {
        Outline::Line => {
            let length = w.hypot(h).max(0.01);
            ((w / length, h / length), (w / length, h / length))
        }
        // Bent and curved connectors leave and arrive along the horizontal axis.
        Outline::Path { open: true, .. } => ((1.0, 0.0), (1.0, 0.0)),
        _ => return Vec::new(),
    };
    let size = (item.stroke_width * 3.0).max(6.0);
    let head = |tip: (f64, f64), direction: (f64, f64)| {
        let back = (tip.0 - direction.0 * size, tip.1 - direction.1 * size);
        let side = (-direction.1 * size * 0.45, direction.0 * size * 0.45);
        OfficeLayoutItemDto {
            shape: Some("path".to_string()),
            path: Some(format!(
                "F1M{},{}L{},{}L{},{}Z",
                round(tip.0),
                round(tip.1),
                round(back.0 + side.0),
                round(back.1 + side.1),
                round(back.0 - side.0),
                round(back.1 - side.1)
            )),
            fill_color: item.stroke_color.clone(),
            stroke_color: None,
            stroke_width: 0.0,
            stroke_dash: None,
            blocks: Vec::new(),
            ..item.clone()
        }
    };
    let mut heads = Vec::new();
    if line.tail {
        heads.push(head((w, h), end));
    }
    if line.head {
        heads.push(head((0.0, 0.0), (-start.0, -start.1)));
    }
    heads
}

fn border_line(line: &Line) -> Option<OfficeBorderDto> {
    line.is_visible().then(|| OfficeBorderDto {
        color: line.color.unwrap_or(Color::BLACK).hex(),
        width: round(line.width.unwrap_or(1.0).clamp(0.5, 20.0)),
    })
}

#[derive(Clone, Copy)]
struct TableOptions {
    first_row: bool,
    last_row: bool,
    first_column: bool,
    last_column: bool,
    banded_rows: bool,
    banded_columns: bool,
}

#[derive(Clone, Default)]
struct TableCellStyle {
    fill: Option<Fill>,
    characters: CharacterStyle,
    borders: OfficeBordersDto,
}

/// One conditional part of a table style, with its inner lines kept apart from its edges.
#[derive(Clone, Default)]
struct TableStylePart {
    fill: Option<Fill>,
    characters: CharacterStyle,
    edges: OfficeBordersDto,
    inside_horizontal: Option<OfficeBorderDto>,
    inside_vertical: Option<OfficeBorderDto>,
}

#[derive(Default)]
struct TableStyle(BTreeMap<&'static str, TableStylePart>);

const TABLE_PARTS: [&str; 9] = [
    "wholeTbl", "band1H", "band2H", "band1V", "band2V", "lastCol", "firstCol", "lastRow",
    "firstRow",
];

impl TableStyle {
    fn resolve(id: Option<String>, styles: Option<XmlNode<'_>>, palette: Palette<'_>) -> Self {
        let Some(id) = id else {
            return Self::default();
        };
        let id = id.trim();
        let node = styles
            .into_iter()
            .flat_map(XmlNode::children)
            .find(|style| {
                style
                    .attr("styleId")
                    .is_some_and(|style_id| style_id.eq_ignore_ascii_case(id))
            });
        match node {
            Some(node) => Self::parse(node, palette),
            None => Self::built_in(id, palette),
        }
    }

    fn parse(node: XmlNode<'_>, palette: Palette<'_>) -> Self {
        let mut parts = BTreeMap::new();
        for name in TABLE_PARTS {
            let Some(part) = node.child(name) else {
                continue;
            };
            let cell = part.child("tcStyle");
            let fill = cell.and_then(|cell| {
                cell.child("fill")
                    .and_then(|fill| palette.fill_in(fill))
                    .or_else(|| palette.styled_fill(cell.child("fillRef")?))
            });
            let text = part.child("tcTxStyle");
            let border = |name: &str| {
                let border = cell?.path(&["tcBdr", name])?;
                border_line(&match border.child("ln") {
                    Some(line) => palette.line(line),
                    None => palette.styled_line(border.child("lnRef")?)?,
                })
            };
            parts.insert(
                name,
                TableStylePart {
                    fill,
                    characters: CharacterStyle {
                        bold: text
                            .and_then(|text| text.attr("b"))
                            .map(|value| value == "on"),
                        italic: text
                            .and_then(|text| text.attr("i"))
                            .map(|value| value == "on"),
                        color: text.and_then(|text| palette.color_in(text)),
                        ..CharacterStyle::default()
                    },
                    edges: ["left", "top", "right", "bottom"].map(border),
                    inside_horizontal: border("insideH"),
                    inside_vertical: border("insideV"),
                },
            );
        }
        Self(parts)
    }

    /// PowerPoint leaves its own default styles out of files that only mention their id.
    fn built_in(id: &str, palette: Palette<'_>) -> Self {
        let grid = |color: Color| {
            Some(OfficeBorderDto {
                color: color.hex(),
                width: 1.33,
            })
        };
        let whole = |fill: Option<Color>, line: Color, text: Option<Color>| TableStylePart {
            fill: fill.map(Fill::Solid),
            characters: CharacterStyle {
                color: text,
                ..CharacterStyle::default()
            },
            edges: [grid(line), grid(line), grid(line), grid(line)],
            inside_horizontal: grid(line),
            inside_vertical: grid(line),
        };
        let dark = palette.scheme("tx1").unwrap_or(Color::BLACK);
        let light = palette.scheme("bg1").unwrap_or(Color::WHITE);
        let accent = match id.to_ascii_uppercase().as_str() {
            "{2D5ABB26-0587-4C30-8999-92F81FD0307C}" => return Self::default(),
            "{5940675A-B579-460E-94D1-54222C63F5DA}" => {
                return Self(BTreeMap::from([("wholeTbl", whole(None, dark, None))]));
            }
            "{073A0DAA-6AF3-43AB-8588-CEC1D06C72B9}" => "tx1",
            "{21E4AEA4-8DFA-4A89-87EB-49C32662AFE0}" => "accent2",
            "{F5AB1C69-6EDB-4FF4-983F-18BD219EF322}" => "accent3",
            "{00A15C55-8517-42AA-B614-E9B94910E393}" => "accent4",
            "{7DF18680-E054-41AD-8BC1-D1AEF772440D}" => "accent5",
            "{93296810-A885-4BE3-A3E7-6D5BEEA58F35}" => "accent6",
            _ => "accent1",
        };
        let accent = palette.scheme(accent).unwrap_or(dark);
        let strong = |fill: Color| TableStylePart {
            fill: Some(Fill::Solid(fill)),
            characters: CharacterStyle {
                bold: Some(true),
                color: Some(light),
                ..CharacterStyle::default()
            },
            ..TableStylePart::default()
        };
        Self(BTreeMap::from([
            (
                "wholeTbl",
                whole(Some(light.mix(accent, 0.2)), light, Some(dark)),
            ),
            (
                "band1H",
                TableStylePart {
                    fill: Some(Fill::Solid(light.mix(accent, 0.4))),
                    ..TableStylePart::default()
                },
            ),
            ("firstCol", strong(accent)),
            ("lastCol", strong(accent)),
            ("lastRow", strong(accent)),
            ("firstRow", strong(accent)),
        ]))
    }

    fn part(
        &self,
        options: TableOptions,
        row: usize,
        rows: usize,
        column: usize,
        columns: usize,
    ) -> TableCellStyle {
        let body_row = row.saturating_sub(usize::from(options.first_row));
        let body_column = column.saturating_sub(usize::from(options.first_column));
        let is_first_row = options.first_row && row == 0;
        let is_last_row = options.last_row && row + 1 == rows;
        let applies = |name: &str| match name {
            "wholeTbl" => true,
            "band1H" | "band2H" => {
                options.banded_rows
                    && !is_first_row
                    && !is_last_row
                    && body_row.is_multiple_of(2) == (name == "band1H")
            }
            "band1V" | "band2V" => {
                options.banded_columns && body_column.is_multiple_of(2) == (name == "band1V")
            }
            "firstCol" => options.first_column && column == 0,
            "lastCol" => options.last_column && column + 1 == columns,
            "firstRow" => is_first_row,
            _ => is_last_row,
        };
        let mut style = TableCellStyle::default();
        for name in TABLE_PARTS {
            let Some(part) = self.0.get(name).filter(|_| applies(name)) else {
                continue;
            };
            if part.fill.is_some() {
                style.fill.clone_from(&part.fill);
            }
            style.characters.overlay(&part.characters);
            let whole = name == "wholeTbl";
            let on_edge = [
                !whole || column == 0,
                !whole || row == 0,
                !whole || column + 1 == columns,
                !whole || row + 1 == rows,
            ];
            for (side, border) in style.borders.iter_mut().enumerate() {
                let line = if on_edge[side] {
                    &part.edges[side]
                } else if side % 2 == 0 {
                    &part.inside_vertical
                } else {
                    &part.inside_horizontal
                };
                if line.is_some() {
                    border.clone_from(line);
                }
            }
        }
        style
    }
}
