//! The parts of one Office file that a page needs, read once before any layout work starts.
use std::cell::Cell;
use std::collections::BTreeMap;
use std::io::{Read, Seek};

use zip::ZipArchive;

use super::super::types::OfficeLayoutItemDto;
use super::super::{
    normalize_zip_target, read_office_zip_text, OfficeContext, OfficeReadError, OfficeResult,
};
use super::image::MediaIndex;
use super::layout::{image_item, part_base_dir, rels_path_for_part};
use super::xml::{XmlNode, XmlTree};

const MAX_RELATIONSHIP_BYTES: u64 = 2 * 1024 * 1024;
/// Runs, cells and shapes one page may hold.
pub(super) const MAX_OFFICE_PAGE_ELEMENTS: usize = 4_000;
/// Bound both the native layout and its escaped form in the 4 MiB control message.
pub(super) const MAX_OFFICE_LAYOUT_JSON_BYTES: usize = 1536 * 1024;

#[derive(Clone, Debug)]
pub(super) struct Relationship {
    /// The last segment of the relationship type, such as `slideLayout`.
    kind: String,
    /// The package part it points to; external targets have none.
    target: Option<String>,
}

#[derive(Default)]
pub(super) struct Package {
    parts: BTreeMap<String, String>,
    relationships: BTreeMap<String, BTreeMap<String, Relationship>>,
    media: MediaIndex,
    page_elements: Cell<usize>,
}

impl Package {
    pub(super) fn open<R: Read + Seek>(
        context: &mut OfficeContext,
        zip: &mut ZipArchive<R>,
        media_root: &'static str,
    ) -> OfficeResult<Self> {
        Ok(Self {
            media: MediaIndex::build(context, zip, media_root)?,
            ..Self::default()
        })
    }

    /// Reads a part and its relationships unless it is already here. Says whether it exists.
    pub(super) fn load<R: Read + Seek>(
        &mut self,
        context: &mut OfficeContext,
        zip: &mut ZipArchive<R>,
        part: &str,
        max_bytes: u64,
    ) -> OfficeResult<bool> {
        if self.parts.contains_key(part) {
            return Ok(true);
        }
        let Some(xml) = read_office_zip_text(context, zip, part, max_bytes)? else {
            return Ok(false);
        };
        let rels = rels_path_for_part(part);
        if let Some(rels_xml) = read_office_zip_text(context, zip, &rels, MAX_RELATIONSHIP_BYTES)? {
            let relationships = parse_relationships(context, &rels_xml, &part_base_dir(part))?;
            self.relationships.insert(part.to_string(), relationships);
        }
        self.parts.insert(part.to_string(), xml);
        Ok(true)
    }

    /// Like `load`, but a part the preview can do without only stops at cancellation.
    pub(super) fn load_optional<R: Read + Seek>(
        &mut self,
        context: &mut OfficeContext,
        zip: &mut ZipArchive<R>,
        part: &str,
        max_bytes: u64,
    ) -> OfficeResult<bool> {
        match self.load(context, zip, part, max_bytes) {
            Err(OfficeReadError::BudgetExhausted) => Ok(false),
            result => result,
        }
    }

    pub(super) fn parse<'a>(
        &'a self,
        context: &mut OfficeContext,
        part: &str,
    ) -> OfficeResult<Option<XmlTree<'a>>> {
        self.parts
            .get(part)
            .map(|xml| XmlTree::parse(context, xml))
            .transpose()
    }

    /// Word moves the XML into its parsed trees. Relationships and media stay here.
    pub(super) fn take_parts(&mut self) -> BTreeMap<String, String> {
        std::mem::take(&mut self.parts)
    }

    /// The part a relationship points to, when it stays inside the package.
    pub(super) fn target(&self, part: &str, id: &str) -> Option<&str> {
        self.relationships.get(part)?.get(id)?.target.as_deref()
    }

    /// Every internal target of this kind, in relationship-id order.
    pub(super) fn targets_of_kind(&self, part: &str, kind: &str) -> Vec<String> {
        self.relationships
            .get(part)
            .into_iter()
            .flat_map(BTreeMap::values)
            .filter(|relationship| relationship.kind.eq_ignore_ascii_case(kind))
            .filter_map(|relationship| relationship.target.clone())
            .collect()
    }

    pub(super) fn target_of_kind(&self, part: &str, kind: &str) -> Option<String> {
        self.targets_of_kind(part, kind).into_iter().next()
    }

    /// Points `item` at a related picture. False when it is missing or unsupported.
    pub(super) fn attach_picture(
        &self,
        part: &str,
        relationship: &str,
        item: &mut OfficeLayoutItemDto,
    ) -> bool {
        let Some((image_ref, byte_length)) = self
            .target(part, relationship)
            .and_then(|target| self.media.find(target))
        else {
            return false;
        };
        let picture = image_item(image_ref, byte_length);
        item.kind = picture.kind;
        item.image_name = picture.image_name;
        item.mime_type = picture.mime_type;
        item.image_ref = picture.image_ref;
        item.image_byte_length = picture.image_byte_length;
        true
    }

    pub(super) fn media_names(&self) -> Vec<String> {
        self.media.names()
    }

    pub(super) fn start_page(&self) {
        self.page_elements.set(MAX_OFFICE_PAGE_ELEMENTS);
    }

    /// Roughly the memory of everything here but the parts themselves.
    pub(super) fn retained_bytes(&self) -> usize {
        let parts = self.parts.iter().map(|(name, xml)| name.len() + xml.len());
        let relationships = self.relationships.values().flatten().map(|(id, relation)| {
            128 + id.len() + relation.kind.len() + relation.target.as_ref().map_or(0, String::len)
        });
        parts.sum::<usize>() + relationships.sum::<usize>() + self.media.retained_bytes()
    }

    pub(super) fn elements_left(&self) -> usize {
        self.page_elements.get()
    }

    pub(super) fn set_elements_left(&self, count: usize) {
        self.page_elements.set(count);
    }

    /// Takes one element from the page's budget. False when it is used up.
    pub(super) fn take_element(&self) -> bool {
        let left = self.page_elements.get();
        self.page_elements.set(left.saturating_sub(1));
        left > 0
    }
}

fn parse_relationships(
    context: &mut OfficeContext,
    xml: &str,
    base_dir: &str,
) -> OfficeResult<BTreeMap<String, Relationship>> {
    let tree = XmlTree::parse(context, xml)?;
    let relationships = tree
        .root()
        .children()
        .filter(|node| node.is("Relationship"))
        .filter_map(|node| {
            let external = node
                .attr("TargetMode")
                .is_some_and(|mode| !mode.eq_ignore_ascii_case("internal"));
            let target = node.attr("Target")?;
            let relationship = Relationship {
                kind: node
                    .attr("Type")
                    .and_then(|kind| kind.rsplit('/').next().map(str::to_string))
                    .unwrap_or_default(),
                target: (!external).then(|| normalize_zip_target(base_dir, &target)),
            };
            Some((node.attr("Id")?.into_owned(), relationship))
        })
        .collect();
    Ok(relationships)
}

/// The branch of an `AlternateContent` this preview can draw.
pub(super) fn alternate_content<'t>(
    node: XmlNode<'t>,
    prefers_choice: impl Fn(&str) -> bool,
) -> Option<XmlNode<'t>> {
    let choice = node.children().find(|child| {
        child.is("Choice")
            && child
                .attr("Requires")
                .is_some_and(|requires| requires.split_whitespace().all(&prefers_choice))
    });
    choice
        .or_else(|| {
            node.child("Fallback")
                .filter(|fallback| fallback.children().next().is_some())
        })
        .or_else(|| node.child("Choice"))
}

/// Count without allocating another copy. System.Text.Json escapes non-ASCII scalars,
/// HTML-sensitive ASCII and embedded quotes on the way to the App. Reserve room for
/// the 96 Ki character text preview and the rest of the control message.
pub(super) fn budgeted_json_length<T: serde::Serialize>(value: &T) -> usize {
    struct Counter {
        native: usize,
        escaped: usize,
    }
    impl std::io::Write for Counter {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.native += bytes.len();
            for &byte in bytes {
                self.escaped += match byte {
                    b'&' | b'<' | b'>' | b'\'' | b'+' | b'`' | b'\\' => 6,
                    0..=0x7f => 1,
                    0x80..=0xbf => 0, // continuation byte
                    0xc0..=0xef => 6,
                    _ => 12, // surrogate pair
                };
            }
            Ok(bytes.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }
    let mut counter = Counter {
        native: 0,
        escaped: 0,
    };
    if serde_json::to_writer(&mut counter, value).is_err() {
        return MAX_OFFICE_LAYOUT_JSON_BYTES + 1;
    }
    // 1.5 MiB native or 2.5 MiB escaped, whichever fills first.
    counter.native.max((counter.escaped * 3).div_ceil(5))
}

#[cfg(test)]
pub(super) fn json_length<T: serde::Serialize>(value: &T) -> usize {
    serde_json::to_vec(value).expect("layout JSON").len()
}
