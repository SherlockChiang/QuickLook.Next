//! Bounded XML tree. Its nodes only point into the source text, so a part costs 20 bytes per element
//! on top of its own decompressed XML. The caller lends that text, or hands it over with the tree.
use std::borrow::Cow;

use quick_xml::events::attributes::Attributes;
use quick_xml::events::Event;
use quick_xml::{Reader, XmlVersion};

use super::super::{xml_general_ref, xml_unescape_str, OfficeContext, OfficeResult};
use nodes::{XmlNodeData, DECODED_TEXT, NO_NODE, SOURCE_TEXT};

mod nodes;
#[cfg(test)]
mod tests;

const MAX_OFFICE_XML_DEPTH: usize = 128;
pub(super) struct XmlTree<'a> {
    source: Cow<'a, str>,
    nodes: Vec<XmlNodeData>,
    decoded: Vec<Box<str>>,
    is_cut: bool,
}

#[derive(Clone, Copy)]
pub(super) struct XmlNode<'t> {
    tree: &'t XmlTree<'t>,
    index: u32,
}

/// The part of a name after its namespace prefix.
fn local(name: &str) -> &str {
    name.rsplit_once(':').map_or(name, |(_, local)| local)
}

/// The elements whose text matters. White space between other elements would only cost memory.
fn keeps_text(name: &str) -> bool {
    matches!(
        local(name),
        "t" | "v"
            | "f"
            | "instrText"
            | "Pages"
            | "tableStyleId"
            | "align"
            | "posOffset"
            | "pctPosHOffset"
            | "pctPosVOffset"
            | "pctWidth"
            | "pctHeight"
    )
}

impl<'a> XmlTree<'a> {
    /// Malformed input keeps everything read before the error, like the other Office readers.
    pub(super) fn parse(context: &mut OfficeContext, xml: &'a str) -> OfficeResult<Self> {
        let mut reader = Reader::from_str(xml);
        let mut tree = Self {
            source: Cow::Borrowed(xml),
            nodes: vec![XmlNodeData::new(0, 0, 0)],
            decoded: Vec::new(),
            is_cut: false,
        };
        // Each open element with the last child added to it.
        let mut open: Vec<(u32, u32)> = vec![(0, NO_NODE)];
        let mut skipped_depth = 0usize;
        let mut event_count = 0usize;
        loop {
            let event = reader.read_event();
            event_count += 1;
            context.check_xml_event(event_count)?;
            if tree.nodes.len() > context.remaining_xml_nodes {
                tree.is_cut = true;
                break;
            }
            match event {
                Ok(Event::Start(e)) => {
                    if skipped_depth > 0 || open.len() > MAX_OFFICE_XML_DEPTH {
                        skipped_depth += 1;
                        continue;
                    }
                    let index = tree.append_tag(&mut open, &e);
                    open.push((index, NO_NODE));
                }
                Ok(Event::Empty(e)) if skipped_depth == 0 => {
                    tree.append_tag(&mut open, &e);
                }
                Ok(Event::End(_)) => {
                    if skipped_depth > 0 {
                        skipped_depth -= 1;
                    } else if open.len() > 1 {
                        open.pop();
                    }
                }
                Ok(Event::Text(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    let raw: &str = e.as_ref();
                    let decoded = raw.contains('&').then(|| xml_unescape_str(raw));
                    tree.append_text(&mut open, raw, decoded);
                }
                Ok(Event::CData(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    tree.append_text(&mut open, e.as_ref(), None);
                }
                Ok(Event::GeneralRef(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    let decoded = xml_general_ref(e.as_ref());
                    tree.append_text(&mut open, "", Some(decoded));
                }
                Ok(Event::Eof) | Err(_) => break,
                _ => {}
            }
        }
        context.remaining_xml_nodes = context.remaining_xml_nodes.saturating_sub(tree.nodes.len());
        Ok(tree)
    }

    /// Like `parse`, for a tree that outlives the caller's text.
    pub(super) fn parse_owned(
        context: &mut OfficeContext,
        xml: String,
    ) -> OfficeResult<XmlTree<'static>> {
        let XmlTree {
            mut nodes,
            mut decoded,
            is_cut,
            ..
        } = XmlTree::parse(context, &xml)?;
        nodes.shrink_to_fit();
        decoded.shrink_to_fit();
        Ok(XmlTree {
            source: Cow::Owned(xml),
            nodes,
            decoded,
            is_cut,
        })
    }

    pub(super) fn node(&self, index: u32) -> XmlNode<'_> {
        XmlNode { tree: self, index }
    }

    /// The memory this tree takes together with its source.
    pub(super) fn retained_bytes(&self) -> usize {
        let decoded = self.decoded.iter().map(|text| 32 + text.len());
        self.source.len()
            + self.nodes.len() * std::mem::size_of::<XmlNodeData>()
            + decoded.sum::<usize>()
    }

    /// The part had more elements than the preview may keep.
    pub(super) fn is_cut(&self) -> bool {
        self.is_cut
    }

    fn wants_text(&self, open: &[(u32, u32)]) -> bool {
        let Some((parent, _)) = open.last() else {
            return false;
        };
        let parent = &self.nodes[*parent as usize];
        keeps_text(&self.slice(parent)[..parent.name_len as usize])
    }

    /// The document element, or an empty node when the part has none.
    pub(super) fn root(&self) -> XmlNode<'_> {
        let document = XmlNode {
            tree: self,
            index: 0,
        };
        document.children().next().unwrap_or(document)
    }
}

pub(super) struct XmlChildren<'t> {
    tree: &'t XmlTree<'t>,
    next: u32,
}

impl<'t> Iterator for XmlChildren<'t> {
    type Item = XmlNode<'t>;

    fn next(&mut self) -> Option<Self::Item> {
        while self.next != NO_NODE {
            let index = self.next;
            let node = &self.tree.nodes[index as usize];
            self.next = node.next_sibling;
            if node.is_element() {
                return Some(XmlNode {
                    tree: self.tree,
                    index,
                });
            }
        }
        None
    }
}

impl<'t> XmlNode<'t> {
    fn data(self) -> &'t XmlNodeData {
        &self.tree.nodes[self.index as usize]
    }

    fn tag(self) -> (&'t str, usize) {
        let data = self.data();
        (self.tree.slice(data), data.name_len as usize)
    }

    pub(super) fn index(self) -> u32 {
        self.index
    }

    /// The element's local name.
    pub(super) fn name(self) -> &'t str {
        let (tag, name_len) = self.tag();
        local(&tag[..name_len])
    }

    pub(super) fn is(self, name: &str) -> bool {
        self.name() == name
    }

    pub(super) fn children(self) -> XmlChildren<'t> {
        XmlChildren {
            tree: self.tree,
            next: self.data().first_child,
        }
    }

    pub(super) fn child(self, name: &str) -> Option<XmlNode<'t>> {
        self.children().find(|child| child.is(name))
    }

    pub(super) fn path(self, names: &[&str]) -> Option<XmlNode<'t>> {
        names.iter().try_fold(self, |node, name| node.child(name))
    }

    /// The first element of this name anywhere below, in document order.
    pub(super) fn descendant(self, name: &str) -> Option<XmlNode<'t>> {
        self.children().find_map(|child| {
            if child.is(name) {
                Some(child)
            } else {
                child.descendant(name)
            }
        })
    }

    pub(super) fn any_child(self, names: &[&str]) -> Option<XmlNode<'t>> {
        self.children().find(|child| names.contains(&child.name()))
    }

    pub(super) fn text(self) -> String {
        let mut text = String::new();
        let mut next = self.data().first_child;
        while next != NO_NODE {
            let node = &self.tree.nodes[next as usize];
            match node.name_len {
                SOURCE_TEXT => text.push_str(self.tree.slice(node)),
                DECODED_TEXT => text.push_str(&self.tree.decoded[node.start as usize]),
                _ => {}
            }
            next = node.next_sibling;
        }
        text
    }

    /// An attribute by local name. An unprefixed attribute wins, so `id` and `r:id` stay apart.
    pub(super) fn attr(self, name: &str) -> Option<Cow<'t, str>> {
        self.find_attr(name, false)
    }

    /// A namespaced attribute such as `r:id`, by local name.
    pub(super) fn prefixed_attr(self, name: &str) -> Option<Cow<'t, str>> {
        self.find_attr(name, true)
    }

    fn find_attr(self, name: &str, prefixed_only: bool) -> Option<Cow<'t, str>> {
        let (tag, name_len) = self.tag();
        let mut attributes = Attributes::new(tag, name_len);
        let mut prefixed = None;
        for attribute in attributes.with_checks(false).flatten() {
            let key = attribute.key.0;
            let exact = key == name;
            if exact && !prefixed_only {
                return attribute.normalized_value(XmlVersion::Implicit1_0).ok();
            }
            if !exact && prefixed.is_none() && local(key) == name {
                prefixed = attribute.normalized_value(XmlVersion::Implicit1_0).ok();
                if prefixed_only {
                    break;
                }
            }
        }
        prefixed
    }

    pub(super) fn number(self, name: &str) -> Option<f64> {
        self.attr(name)?
            .trim()
            .parse::<f64>()
            .ok()
            .filter(|value| value.is_finite())
    }

    pub(super) fn flag(self, name: &str) -> Option<bool> {
        parse_flag(&self.attr(name)?)
    }
}

pub(super) fn parse_flag(value: &str) -> Option<bool> {
    match value {
        "1" | "true" | "on" | "True" | "TRUE" => Some(true),
        "0" | "false" | "off" | "none" | "False" | "FALSE" => Some(false),
        _ => None,
    }
}
