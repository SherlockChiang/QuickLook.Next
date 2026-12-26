use std::collections::BTreeMap;

use quick_xml::events::Event;
use quick_xml::Reader;

#[cfg(test)]
mod tests;

use super::super::{
    attr_value, local_xml_name, normalize_zip_target, OfficeContext, OfficeLayoutItemDto,
    OfficeResult,
};
use super::image::{image_mime_type, MediaIndex};

pub(super) struct OfficeImagePlacement<'a> {
    pub(super) rel_id: &'a str,
    pub(super) x: f64,
    pub(super) y: f64,
    pub(super) width: f64,
    pub(super) height: f64,
    pub(super) z_index: usize,
}

pub(super) fn image_item_from_relationship(
    media: &MediaIndex,
    base_dir: &str,
    rels: &BTreeMap<String, String>,
    placement: OfficeImagePlacement<'_>,
    image_budget: &mut usize,
) -> Option<OfficeLayoutItemDto> {
    let OfficeImagePlacement {
        rel_id,
        x,
        y,
        width,
        height,
        z_index,
    } = placement;
    if rel_id.is_empty() || *image_budget == 0 || width <= 1.0 || height <= 1.0 {
        return None;
    }
    let path = normalize_zip_target(base_dir, rels.get(rel_id)?);
    let (image_ref, image_byte_length) = media.find(&path)?;
    *image_budget -= 1;
    Some(OfficeLayoutItemDto {
        x,
        y,
        width,
        height,
        z_index,
        ..image_item(image_ref, image_byte_length)
    })
}

/// An unplaced item for a picture inside the package.
pub(super) fn image_item(image_ref: &str, byte_length: u64) -> OfficeLayoutItemDto {
    OfficeLayoutItemDto {
        kind: "image".to_string(),
        image_name: image_ref.rsplit('/').next().map(str::to_string),
        mime_type: image_mime_type(&image_ref.to_ascii_lowercase()).map(str::to_string),
        image_ref: Some(image_ref.to_string()),
        image_byte_length: Some(byte_length),
        ..OfficeLayoutItemDto::default()
    }
}

pub(super) fn parse_relationships(
    context: &OfficeContext,
    xml: &str,
) -> OfficeResult<BTreeMap<String, String>> {
    let mut reader = Reader::from_str(xml);
    let mut rels = BTreeMap::new();
    let mut event_count = 0;
    loop {
        let event = reader.read_event();
        event_count += 1;
        context.check_xml_event(event_count)?;
        match event {
            Ok(Event::Empty(e)) | Ok(Event::Start(e)) => {
                if local_xml_name(e.name().as_ref()) == "relationship" {
                    if let (Some(id), Some(target)) =
                        (attr_value(&e, "id"), attr_value(&e, "target"))
                    {
                        rels.insert(id, target);
                    }
                }
            }
            Ok(Event::Eof) => break,
            Err(_) => break,
            _ => {}
        }
    }
    Ok(rels)
}

pub(super) fn rels_path_for_part(part_path: &str) -> String {
    let normalized = part_path.replace('\\', "/");
    let (dir, name) = match normalized.rsplit_once('/') {
        Some((dir, name)) => (format!("{dir}/"), name.to_string()),
        None => (String::new(), normalized),
    };
    format!("{dir}_rels/{name}.rels")
}

pub(super) fn part_base_dir(part_path: &str) -> String {
    let normalized = part_path.replace('\\', "/");
    normalized
        .rsplit_once('/')
        .map(|(dir, _)| format!("{dir}/"))
        .unwrap_or_default()
}
