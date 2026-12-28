//! The table of contents that a document brings along.

use std::collections::{HashMap, HashSet};

use lopdf::{Dictionary, Document, Object, ObjectId};
use serde::Serialize;

use super::characters;
use super::font::{as_number, number, value};
use super::page::PageGeometry;

pub(super) const MAX_OUTLINE_ITEMS: usize = 5_000;
const MAX_OUTLINE_DEPTH: usize = 16;
const MAX_TITLE_CHARS: usize = 200;
const MAX_NAME_TREE_DEPTH: u32 = 32;
/// Nodes of the tree of names that all items together may look at.
const MAX_NAME_NODES: usize = 200_000;

#[derive(Serialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct OutlineItem {
    title: String,
    level: usize,
    /// Nothing when the title leads nowhere in this document.
    #[serde(skip_serializing_if = "Option::is_none")]
    page_index: Option<usize>,
    /// How far down that page, in points.
    #[serde(skip_serializing_if = "Option::is_none")]
    top: Option<f64>,
    is_open: bool,
}

/// All titles in reading order, and whether some were left out.
pub(super) fn read_outline(document: &Document, pages: &[ObjectId]) -> (Vec<OutlineItem>, bool) {
    let mut reader = OutlineReader {
        document,
        pages: pages.iter().enumerate().map(|(i, id)| (*id, i)).collect(),
        name_nodes: MAX_NAME_NODES,
        items: Vec::new(),
        seen: HashSet::new(),
        is_truncated: false,
    };
    if let Some(root) = document
        .catalog()
        .ok()
        .and_then(|catalog| value(document, catalog, b"Outlines")?.as_dict().ok())
    {
        reader.follow(root, 0);
    }
    (reader.items, reader.is_truncated)
}

struct OutlineReader<'a> {
    document: &'a Document,
    pages: HashMap<ObjectId, usize>,
    name_nodes: usize,
    items: Vec<OutlineItem>,
    seen: HashSet<ObjectId>,
    is_truncated: bool,
}

impl<'a> OutlineReader<'a> {
    fn follow(&mut self, parent: &'a Dictionary, level: usize) {
        let mut next = parent.get(b"First").and_then(Object::as_reference).ok();
        while let Some(id) = next {
            // A damaged list may lead back to where it has been.
            if !self.seen.insert(id) {
                return;
            }
            if self.items.len() == MAX_OUTLINE_ITEMS || level == MAX_OUTLINE_DEPTH {
                self.is_truncated = true;
                return;
            }
            let Ok(item) = self.document.get_dictionary(id) else {
                return;
            };
            self.add(item, level);
            self.follow(item, level + 1);
            next = item.get(b"Next").and_then(Object::as_reference).ok();
        }
    }

    fn add(&mut self, item: &'a Dictionary, level: usize) {
        let decoded = value(self.document, item, b"Title")
            .and_then(|title| lopdf::decode_text_string(title).ok())
            .unwrap_or_default();
        let mut title = String::new();
        for character in decoded.chars().take(MAX_TITLE_CHARS) {
            characters::push(&mut title, character);
        }
        let place = self.destination(item);
        self.items.push(OutlineItem {
            title: title.trim().to_owned(),
            level,
            page_index: place.map(|(page, _)| page),
            top: place.and_then(|(_, top)| top),
            is_open: number(self.document, item, b"Count").is_some_and(|count| count > 0.0),
        });
    }

    fn destination(&mut self, item: &'a Dictionary) -> Option<(usize, Option<f64>)> {
        let direct = value(self.document, item, b"Dest");
        let target = direct.or_else(|| {
            let action = value(self.document, item, b"A")?.as_dict().ok()?;
            let kind = value(self.document, action, b"S")?.as_name().ok()?;
            // Others open files or web pages.
            (kind == b"GoTo").then(|| value(self.document, action, b"D"))?
        })?;
        let place = match target {
            Object::Name(name) | Object::String(name, _) => self.named(name)?,
            place => place,
        };
        let place = match place {
            Object::Dictionary(place) => value(self.document, place, b"D")?,
            place => place,
        };
        self.place(place.as_array().ok()?)
    }

    fn named(&mut self, name: &[u8]) -> Option<&'a Object> {
        let catalog = self.document.catalog().ok()?;
        let old = value(self.document, catalog, b"Dests")
            .and_then(|names| value(self.document, names.as_dict().ok()?, name));
        if old.is_some() {
            return old;
        }
        let names = value(self.document, catalog, b"Names")?.as_dict().ok()?;
        let tree = value(self.document, names, b"Dests")?.as_dict().ok()?;
        self.find(tree, name, 0)
    }

    fn find(&mut self, node: &'a Dictionary, name: &[u8], depth: u32) -> Option<&'a Object> {
        self.name_nodes = self.name_nodes.checked_sub(1)?;
        if let Some(Object::Array(limits)) = value(self.document, node, b"Limits") {
            if let [first, last] = limits.as_slice() {
                let (first, last) = (first.as_str().ok()?, last.as_str().ok()?);
                if name < first || name > last {
                    return None;
                }
            }
        }
        if let Some(Object::Array(names)) = value(self.document, node, b"Names") {
            let found = names
                .chunks_exact(2)
                .find(|pair| pair[0].as_str().is_ok_and(|other| other == name));
            if let Some(pair) = found {
                return Some(self.document.dereference(&pair[1]).ok()?.1);
            }
        }
        if depth == MAX_NAME_TREE_DEPTH {
            return None;
        }
        let Some(Object::Array(kids)) = value(self.document, node, b"Kids") else {
            return None;
        };
        kids.iter().find_map(|kid| {
            let kid = self.document.dereference(kid).ok()?.1.as_dict().ok()?;
            self.find(kid, name, depth + 1)
        })
    }

    /// The page and, if the place says so, how far down.
    fn place(&self, place: &[Object]) -> Option<(usize, Option<f64>)> {
        let page = *self.pages.get(&place.first()?.as_reference().ok()?)?;
        let at = |index: usize| {
            place
                .get(index)
                .and_then(|value| self.document.dereference(value).ok())
                .and_then(|(_, value)| as_number(value))
        };
        let (left, top) = match place.get(1).and_then(|kind| kind.as_name().ok()) {
            Some(b"XYZ") => (at(2), at(3)),
            Some(b"FitH" | b"FitBH") => (None, at(2)),
            Some(b"FitR") => (at(2), at(5)),
            _ => (None, None),
        };
        let top = top.map(|top| {
            let geometry = PageGeometry::of(self.document, *place[0].as_reference().as_ref().ok()?);
            let (_, down) = geometry.to_view.point(left.unwrap_or(0.0), top);
            Some((down.clamp(0.0, geometry.height) * 100.0).round() / 100.0)
        });
        Some((page, top.flatten()))
    }
}
