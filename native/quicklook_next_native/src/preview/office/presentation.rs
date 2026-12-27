use std::collections::BTreeMap;
use std::io::{Read, Seek};

use zip::ZipArchive;

#[cfg(test)]
mod tests;

use super::super::types::{OfficeBlockDto, OfficeLayerDto, OfficeRunDto};
use super::super::{
    file_name, office_preview_json_with_layout, truncate_preview_text, OfficeContext,
    OfficeLayoutDto, OfficeLayoutItemDto, OfficePageDto, OfficeReadError, OfficeResult,
    OFFICE_EMUS_PER_DIP,
};
use super::drawing_text::ListStyle;
use super::image::append_office_media_summary;
use super::numbered_parts;
use super::package::Package;
use super::shapes::{DrawingContext, Placeholders};
use super::theme::{Color, ColorMap, Fill, Palette, Theme};
use super::window::{PageWindow, ResponseBudget, MAX_OFFICE_PAGES};
use super::xml::{XmlNode, XmlTree};

const MAX_PPT_SLIDE_TITLE_CHARS: usize = 160;
const MAX_SLIDE_PART_BYTES: u64 = 8 * 1024 * 1024;
const PRESENTATION_PART: &str = "ppt/presentation.xml";

pub(in crate::preview) fn render_pptx<R: Read + Seek>(
    path: &str,
    zip: &mut ZipArchive<R>,
    context: &mut OfficeContext,
    window: PageWindow,
) -> OfficeResult<String> {
    let filename = file_name(path);
    let mut package = Package::open(context, zip, "ppt/media/")?;
    let layout = build_pptx_layout(context, zip, &mut package, window)?;
    let slides = layout
        .iter()
        .flat_map(|layout| &layout.pages)
        .filter_map(|page| {
            let mut text = slide_text(&page.items);
            blocks_text(&page.blocks, &mut text);
            (!text.is_empty()).then(|| ppt_slide_summary(&page.title, &text))
        })
        .collect::<Vec<_>>();
    let body = if slides.is_empty() {
        "Status: no extractable slide text".to_string()
    } else {
        slides.join("\n\n")
    };
    let mut text = format!("Name: {filename}\nKind: PowerPoint presentation\n");
    append_office_media_summary(&mut text, &package.media_names());
    text.push('\n');
    text.push_str(&truncate_preview_text(&body));
    Ok(office_preview_json_with_layout(
        path,
        "PowerPoint presentation",
        text,
        "plain",
        "text",
        layout,
    ))
}

/// Some slides of a presentation whose preview is already open.
pub(in crate::preview) fn pptx_pages<R: Read + Seek>(
    zip: &mut ZipArchive<R>,
    context: &mut OfficeContext,
    window: PageWindow,
) -> OfficeResult<Option<OfficeLayoutDto>> {
    let mut package = Package::open(context, zip, "ppt/media/")?;
    build_pptx_layout(context, zip, &mut package, window)
}

/// One slide and the parts it builds on.
struct SlideParts {
    slide: String,
    layout: Option<String>,
    master: Option<String>,
    theme: Option<String>,
}

fn build_pptx_layout<R: Read + Seek>(
    context: &mut OfficeContext,
    zip: &mut ZipArchive<R>,
    package: &mut Package,
    window: PageWindow,
) -> OfficeResult<Option<OfficeLayoutDto>> {
    package.load(context, zip, PRESENTATION_PART, 4 * 1024 * 1024)?;
    let mut order = slide_order(context, zip, package)?;
    let total_page_count = order.len();
    order.truncate(MAX_OFFICE_PAGES);
    let slides = load_slides(context, zip, package, &order, window)?;
    if order.is_empty() {
        return Ok(None);
    }
    let package = &*package;
    let shared = parse_shared_parts(context, package, &slides)?;
    let presentation = shared.get(PRESENTATION_PART).map(XmlTree::root);
    let (width, height) = presentation
        .and_then(|root| root.child("sldSz"))
        .and_then(|size| Some((size.number("cx")?, size.number("cy")?)))
        .map(|(cx, cy)| {
            (
                (cx / OFFICE_EMUS_PER_DIP).clamp(96.0, 8_000.0),
                (cy / OFFICE_EMUS_PER_DIP).clamp(96.0, 8_000.0),
            )
        })
        .unwrap_or((960.0, 540.0));
    let first_number = presentation
        .and_then(|root| root.number("firstSlideNum"))
        .map_or(1, |number| number.clamp(0.0, 9_999.0) as usize);

    let mut deck = Deck {
        package,
        shared: &shared,
        presentation,
        width,
        height,
        layers: Vec::new(),
        layer_index: BTreeMap::new(),
    };
    let mut pages = Vec::new();
    let mut budget = ResponseBudget::default();
    for (position, parts) in slides.iter().enumerate() {
        context.check_cancelled()?;
        let index = window.first() + position;
        let layers_before = deck.layers.len();
        let slide = match parts {
            Some(parts) => package
                .parse(context, &parts.slide)?
                .map(|tree| (parts, tree)),
            None => None,
        };
        // All slides in a response share the XML node budget. Give a cut slide a fresh
        // window unless it already starts one, in which case we must make progress.
        let cut = slide.as_ref().is_some_and(|(_, tree)| tree.is_cut());
        if cut && !pages.is_empty() {
            break;
        }
        let mut page = match &slide {
            Some((parts, tree)) => {
                deck.page(context, parts, tree.root(), index + 1, first_number + index)?
            }
            // A slide that cannot be read keeps its place, so that the others keep theirs.
            None => OfficePageDto {
                title: format!("Slide {}", index + 1),
                simplified: true,
                index: index + 1,
                width,
                height,
                ..OfficePageDto::default()
            },
        };
        page.simplified |= cut;
        if !budget.admit(&mut page, &mut deck.layers[layers_before..]) {
            deck.layers.truncate(layers_before);
            break;
        }
        pages.push(page);
        if cut {
            break;
        }
    }

    Ok(Some(OfficeLayoutDto {
        layout_kind: "presentation".to_string(),
        width,
        height,
        represented_page_count: window.reachable(order.len(), pages.len()),
        total_page_count,
        total_is_estimate: false,
        page_limit: window.page_limit(),
        page_sizes: Vec::new(),
        pages,
        layers: deck.layers,
    }))
}

/// Slide parts in the order PowerPoint shows them.
fn slide_order<R: Read + Seek>(
    context: &mut OfficeContext,
    zip: &ZipArchive<R>,
    package: &Package,
) -> OfficeResult<Vec<String>> {
    let listed = match package.parse(context, PRESENTATION_PART)? {
        Some(tree) => tree
            .root()
            .child("sldIdLst")
            .into_iter()
            .flat_map(XmlNode::children)
            .filter_map(|slide| {
                let id = slide.prefixed_attr("id")?;
                package.target(PRESENTATION_PART, &id).map(str::to_string)
            })
            .collect::<Vec<_>>(),
        None => Vec::new(),
    };
    if !listed.is_empty() {
        return Ok(listed);
    }
    numbered_parts(context, zip, "ppt/slides/", "slide")
}

/// Reads the slides of the window. A slide that is missing or too large leaves a gap.
fn load_slides<R: Read + Seek>(
    context: &mut OfficeContext,
    zip: &mut ZipArchive<R>,
    package: &mut Package,
    order: &[String],
    window: PageWindow,
) -> OfficeResult<Vec<Option<SlideParts>>> {
    let mut slides = Vec::new();
    package.load_optional(context, zip, "ppt/tableStyles.xml", MAX_SLIDE_PART_BYTES)?;
    for slide in order.iter().skip(window.first()).take(window.count()) {
        match package.load(context, zip, slide, MAX_SLIDE_PART_BYTES) {
            Ok(true) => {}
            Ok(false) => {
                slides.push(None);
                continue;
            }
            // Later slides may not fit the shared budget; the ones already read still show.
            Err(OfficeReadError::BudgetExhausted) if !slides.is_empty() => break,
            Err(error) => return Err(error),
        }
        let mut related = |package: &mut Package, part: &str, kind: &str| {
            let Some(target) = package.target_of_kind(part, kind) else {
                return Ok(None);
            };
            let found = package.load_optional(context, zip, &target, MAX_SLIDE_PART_BYTES)?;
            Ok(found.then_some(target))
        };
        let layout = related(package, slide, "slideLayout")?;
        let master = match &layout {
            Some(layout) => related(package, layout, "slideMaster")?,
            None => None,
        };
        let theme = match &master {
            Some(master) => related(package, master, "theme")?,
            None => None,
        };
        for part in [Some(slide), layout.as_ref(), master.as_ref()]
            .into_iter()
            .flatten()
        {
            for kind in ["chart", "diagramDrawing"] {
                for target in package.targets_of_kind(part, kind) {
                    package.load_optional(context, zip, &target, MAX_SLIDE_PART_BYTES)?;
                }
            }
        }
        slides.push(Some(SlideParts {
            slide: slide.clone(),
            layout,
            master,
            theme,
        }));
    }
    Ok(slides)
}

/// Trees of everything but the slides, which are parsed one at a time.
fn parse_shared_parts<'a>(
    context: &mut OfficeContext,
    package: &'a Package,
    slides: &[Option<SlideParts>],
) -> OfficeResult<BTreeMap<String, XmlTree<'a>>> {
    let mut names = vec![
        PRESENTATION_PART.to_string(),
        "ppt/tableStyles.xml".to_string(),
    ];
    for parts in slides.iter().flatten() {
        names.extend(
            [&parts.layout, &parts.master, &parts.theme]
                .into_iter()
                .flatten()
                .cloned(),
        );
        let owners = std::iter::once(&parts.slide)
            .chain(&parts.layout)
            .chain(&parts.master);
        for part in owners {
            for kind in ["chart", "diagramDrawing"] {
                names.extend(package.targets_of_kind(part, kind));
            }
        }
    }
    names.sort();
    names.dedup();
    let mut trees = BTreeMap::new();
    for name in names {
        if let Some(tree) = package.parse(context, &name)? {
            trees.insert(name, tree);
        }
    }
    Ok(trees)
}

struct Deck<'a> {
    package: &'a Package,
    shared: &'a BTreeMap<String, XmlTree<'a>>,
    presentation: Option<XmlNode<'a>>,
    width: f64,
    height: f64,
    layers: Vec<OfficeLayerDto>,
    /// Layers by layout part, and whether the slide hides the artwork behind it.
    layer_index: BTreeMap<(Option<String>, bool), Option<usize>>,
}

fn root_of<'a>(
    shared: &'a BTreeMap<String, XmlTree<'a>>,
    part: &Option<String>,
) -> Option<XmlNode<'a>> {
    shared.get(part.as_deref()?).map(XmlTree::root)
}

impl<'a> Deck<'a> {
    fn page(
        &mut self,
        context: &OfficeContext,
        parts: &SlideParts,
        slide: XmlNode<'_>,
        index: usize,
        number: usize,
    ) -> OfficeResult<OfficePageDto> {
        let shared = self.shared;
        let layout = root_of(shared, &parts.layout);
        let master = root_of(shared, &parts.master);
        let theme = match (&parts.theme, root_of(shared, &parts.theme)) {
            (Some(part), Some(root)) => Theme::parse(part, root),
            _ => Theme::default(),
        };
        let master_map = master
            .and_then(|master| master.child("clrMap"))
            .map(ColorMap::parse)
            .unwrap_or_default();
        let override_map = |node: Option<XmlNode<'_>>| {
            node?
                .path(&["clrMapOvr", "overrideClrMapping"])
                .map(ColorMap::parse)
        };
        let layout_map = override_map(layout).unwrap_or(master_map);
        let slide_map = override_map(Some(slide)).unwrap_or_else(|| layout_map.clone());
        let palette = |map| Palette {
            theme: &theme,
            map,
            placeholder: None,
        };
        let slide_palette = palette(&slide_map);
        let layout_palette = palette(&layout_map);

        let default_text = self
            .presentation
            .and_then(|root| root.child("defaultTextStyle"))
            .map(|style| ListStyle::parse(style, slide_palette))
            .unwrap_or_default();
        let text_style = |name: &str| {
            let mut style = default_text.clone();
            if let Some(node) = master.and_then(|master| master.path(&["txStyles", name])) {
                style.overlay(&ListStyle::parse(node, slide_palette));
            }
            style
        };
        let other_text = text_style("otherStyle");
        let tree_of = |root: Option<XmlNode<'a>>| root?.path(&["cSld", "spTree"]);
        let placeholders = Placeholders {
            layout: tree_of(layout),
            master: tree_of(master),
            title_text: text_style("titleStyle"),
            body_text: text_style("bodyStyle"),
            other_text: other_text.clone(),
            page_width: self.width,
            page_height: self.height,
        };
        self.package.start_page();
        let base = DrawingContext {
            office: context,
            package: self.package,
            parts: shared,
            part: &parts.slide,
            palette: slide_palette,
            shape_text: &other_text,
            placeholders: Some(&placeholders),
            skip_placeholders: false,
            table_styles: shared.get("ppt/tableStyles.xml").map(XmlTree::root),
            document_text: None,
            slide_number: Some(number),
        };

        let hides_artwork = slide.flag("showMasterSp") == Some(false);
        let layer_key = (parts.layout.clone(), hides_artwork);
        let layer = match self.layer_index.get(&layer_key) {
            Some(layer) => *layer,
            None => {
                let mut items = Vec::new();
                let artwork = DrawingContext {
                    palette: layout_palette,
                    placeholders: None,
                    skip_placeholders: true,
                    slide_number: None,
                    ..base
                };
                let layout_hides_master =
                    layout.and_then(|layout| layout.flag("showMasterSp")) == Some(false);
                if !hides_artwork {
                    if let (Some(part), Some(tree), false) =
                        (&parts.master, placeholders.master, layout_hides_master)
                    {
                        DrawingContext { part, ..artwork }.add_tree(tree, &mut items)?;
                    }
                    if let (Some(part), Some(tree)) = (&parts.layout, placeholders.layout) {
                        DrawingContext { part, ..artwork }.add_tree(tree, &mut items)?;
                    }
                }
                let layer = (!items.is_empty()).then(|| {
                    self.layers.push(OfficeLayerDto { items });
                    self.layers.len() - 1
                });
                self.layer_index.insert(layer_key, layer);
                layer
            }
        };

        let mut page = OfficePageDto {
            index,
            width: self.width,
            height: self.height,
            layer,
            ..OfficePageDto::default()
        };
        let backgrounds = [
            (Some(slide), Some(&parts.slide), slide_palette),
            (layout, parts.layout.as_ref(), layout_palette),
            (master, parts.master.as_ref(), layout_palette),
        ];
        let background = backgrounds.into_iter().find_map(|(root, part, palette)| {
            let node = root?.path(&["cSld", "bg"])?;
            background_fill(node, part?, palette)
        });
        let mut items = Vec::new();
        match background {
            Some((Fill::Solid(color), _)) => page.background_color = Some(color.hex()),
            Some((fill @ Fill::Gradient { .. }, _)) => {
                page.background_color = fill.average().map(Color::hex);
                page.background_gradient = fill.gradient();
            }
            Some((Fill::Picture(picture), part)) => {
                let mut item = OfficeLayoutItemDto {
                    width: self.width,
                    height: self.height,
                    behind_text: true,
                    crop: picture.crop,
                    opacity: picture.opacity,
                    ..OfficeLayoutItemDto::default()
                };
                if self
                    .package
                    .attach_picture(&part, &picture.relationship, &mut item)
                {
                    items.push(item);
                }
            }
            Some((Fill::None, _)) | None => {}
        }
        if page.background_color.is_none() {
            page.background_color = slide_palette.scheme("bg1").map(Color::hex);
        }
        if let Some(tree) = slide.path(&["cSld", "spTree"]) {
            base.add_tree(tree, &mut items)?;
        }
        page.title = ppt_slide_title(&items, index, self.height);
        page.items = items;
        Ok(page)
    }
}

/// A background with the part its picture belongs to.
fn background_fill(node: XmlNode<'_>, part: &str, palette: Palette<'_>) -> Option<(Fill, String)> {
    if let Some(properties) = node.child("bgPr") {
        return Some((palette.fill_in(properties)?, part.to_string()));
    }
    let fill = palette.styled_fill(node.child("bgRef")?)?;
    Some((fill, palette.theme.part.clone()))
}

fn item_runs(item: &OfficeLayoutItemDto) -> Vec<&OfficeRunDto> {
    let mut runs = Vec::new();
    collect_runs(&item.blocks, &mut runs);
    runs
}

fn collect_runs<'b>(blocks: &'b [OfficeBlockDto], runs: &mut Vec<&'b OfficeRunDto>) {
    for block in blocks {
        if let Some(paragraph) = &block.paragraph {
            runs.extend(&paragraph.runs);
        }
    }
}

/// Plain text of flowing content, one line per paragraph or table row.
fn blocks_text(blocks: &[OfficeBlockDto], out: &mut String) {
    for block in blocks {
        if let Some(paragraph) = &block.paragraph {
            if let Some(bullet) = &paragraph.bullet {
                out.push_str(&bullet.text);
                out.push(' ');
            }
            for run in &paragraph.runs {
                out.push_str(&run.text);
            }
            out.push('\n');
        }
        if let Some(table) = &block.table {
            for row in &table.rows {
                let cells = row
                    .cells
                    .iter()
                    .map(|cell| {
                        let mut text = String::new();
                        blocks_text(&cell.blocks, &mut text);
                        text.split_whitespace().collect::<Vec<_>>().join(" ")
                    })
                    .collect::<Vec<_>>();
                out.push_str(&format!("| {} |\n", cells.join(" | ")));
            }
        }
    }
}

fn item_text(item: &OfficeLayoutItemDto) -> String {
    let mut text = String::new();
    blocks_text(&item.blocks, &mut text);
    super::super::normalize_preview_lines(&text)
}

fn slide_text(items: &[OfficeLayoutItemDto]) -> String {
    items
        .iter()
        .map(item_text)
        .filter(|text| !text.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}

fn ppt_slide_title(items: &[OfficeLayoutItemDto], slide_index: usize, slide_height: f64) -> String {
    let with_text = || {
        items.iter().filter(|item| {
            item_runs(item)
                .iter()
                .any(|run| !run.text.trim().is_empty())
        })
    };
    let explicit_title = with_text().find(|item| {
        matches!(
            item.placeholder_type.as_deref(),
            Some("title" | "ctrTitle" | "vertTitle")
        )
    });
    let fallback_title = || {
        with_text()
            .filter(|item| {
                !matches!(
                    item.placeholder_type.as_deref(),
                    Some("dt" | "ftr" | "sldNum" | "hdr")
                )
            })
            .min_by_key(|item| ppt_fallback_title_rank(item, slide_height))
    };
    explicit_title
        .or_else(fallback_title)
        .map(item_text)
        .as_deref()
        .and_then(normalize_ppt_slide_title)
        .unwrap_or_else(|| format!("Slide {slide_index}"))
}

fn ppt_fallback_title_rank(item: &OfficeLayoutItemDto, slide_height: f64) -> (u8, i64, i64, u8) {
    let placeholder_rank = match item.placeholder_type.as_deref() {
        Some("subTitle") => 0,
        None => 1,
        Some("body" | "obj") => 2,
        Some(_) => 1,
    };
    let largest = item_runs(item)
        .iter()
        .map(|run| run.font_size)
        .fold(0.0, f64::max);
    let vertical_rank = u8::from(item.y > slide_height.max(1.0) * 0.5);
    let y_rank = (item.y.max(0.0) * 100.0).round() as i64;
    let font_rank = -((largest * 100.0).round() as i64);
    (vertical_rank, font_rank, y_rank, placeholder_rank)
}

fn normalize_ppt_slide_title(text: &str) -> Option<String> {
    let mut title = String::new();
    let mut char_count = 0usize;
    for line in text.lines().map(str::trim).filter(|line| !line.is_empty()) {
        for word in line.split_whitespace() {
            if !title.is_empty() {
                if char_count == MAX_PPT_SLIDE_TITLE_CHARS {
                    title.push('…');
                    return Some(title);
                }
                title.push(' ');
                char_count += 1;
            }
            for character in word.chars() {
                if char_count == MAX_PPT_SLIDE_TITLE_CHARS {
                    title.push('…');
                    return Some(title);
                }
                title.push(character);
                char_count += 1;
            }
        }
    }
    if title.is_empty() {
        return None;
    }
    Some(title)
}

fn ppt_slide_summary(title: &str, text: &str) -> String {
    let body = remove_ppt_title_from_text(text, title);
    if body.is_empty() {
        title.to_string()
    } else {
        format!("{title}\n{body}")
    }
}

fn remove_ppt_title_from_text(text: &str, title: &str) -> String {
    const MAX_SCANNED_LINES: usize = 32;
    const MAX_TITLE_LINES: usize = 8;

    let text = text.trim();
    let mut spans = Vec::with_capacity(MAX_SCANNED_LINES);
    let mut offset = 0usize;
    for segment in text.split_inclusive('\n').take(MAX_SCANNED_LINES) {
        let content_length = segment.trim_end_matches(['\r', '\n']).len();
        spans.push((offset, offset + content_length, offset + segment.len()));
        offset += segment.len();
    }

    for start in 0..spans.len() {
        for end in start..(start + MAX_TITLE_LINES).min(spans.len()) {
            let candidate = &text[spans[start].0..spans[end].1];
            if normalize_ppt_slide_title(candidate).as_deref() != Some(title) {
                continue;
            }
            let before = text[..spans[start].0].trim_end();
            let after = text[spans[end].2..].trim_start();
            return match (before.is_empty(), after.is_empty()) {
                (true, true) => String::new(),
                (true, false) => after.to_string(),
                (false, true) => before.to_string(),
                (false, false) => format!("{before}\n{after}"),
            };
        }
    }

    text.to_string()
}
