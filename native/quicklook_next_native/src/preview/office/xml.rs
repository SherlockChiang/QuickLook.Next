//! Bounded XML tree for Office parts. Names and attributes borrow from the source text, so a part
//! costs a few machine words per element on top of its own decompressed XML.
use std::borrow::Cow;

use quick_xml::events::attributes::Attributes;
use quick_xml::events::{BytesStart, Event};
use quick_xml::{Reader, XmlVersion};

use super::super::{xml_general_ref, xml_unescape_str, OfficeContext, OfficeResult};

#[cfg(test)]
mod tests;

const MAX_OFFICE_XML_DEPTH: usize = 128;
const NO_NODE: u32 = u32::MAX;

struct XmlNodeData<'a> {
    /// Everything between `<` and `>`; empty for text nodes.
    tag: &'a str,
    name_len: usize,
    text: Option<Cow<'a, str>>,
    first_child: u32,
    next_sibling: u32,
}

pub(super) struct XmlTree<'a> {
    nodes: Vec<XmlNodeData<'a>>,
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
            nodes: vec![XmlNodeData {
                tag: "",
                name_len: 0,
                text: None,
                first_child: NO_NODE,
                next_sibling: NO_NODE,
            }],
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
                    let index = tree.append(&mut open, tag_source(xml, &e), e.name().0.len(), None);
                    open.push((index, NO_NODE));
                }
                Ok(Event::Empty(e)) if skipped_depth == 0 => {
                    tree.append(&mut open, tag_source(xml, &e), e.name().0.len(), None);
                }
                Ok(Event::End(_)) => {
                    if skipped_depth > 0 {
                        skipped_depth -= 1;
                    } else if open.len() > 1 {
                        open.pop();
                    }
                }
                Ok(Event::Text(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    let text = xml_unescape_str(e.as_ref());
                    tree.append(&mut open, "", 0, Some(Cow::Owned(text)));
                }
                Ok(Event::CData(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    let text = e.as_ref().to_string();
                    tree.append(&mut open, "", 0, Some(Cow::Owned(text)));
                }
                Ok(Event::GeneralRef(e)) if skipped_depth == 0 && tree.wants_text(&open) => {
                    let text = xml_general_ref(e.as_ref());
                    tree.append(&mut open, "", 0, Some(Cow::Owned(text)));
                }
                Ok(Event::Eof) | Err(_) => break,
                _ => {}
            }
        }
        context.remaining_xml_nodes = context.remaining_xml_nodes.saturating_sub(tree.nodes.len());
        Ok(tree)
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
        keeps_text(&parent.tag[..parent.name_len])
    }

    fn append(
        &mut self,
        open: &mut [(u32, u32)],
        tag: &'a str,
        name_len: usize,
        text: Option<Cow<'a, str>>,
    ) -> u32 {
        let index = self.nodes.len() as u32;
        self.nodes.push(XmlNodeData {
            tag,
            name_len: name_len.min(tag.len()),
            text,
            first_child: NO_NODE,
            next_sibling: NO_NODE,
        });
        if let Some((parent, last_child)) = open.last_mut() {
            if *last_child == NO_NODE {
                self.nodes[*parent as usize].first_child = index;
            } else {
                self.nodes[*last_child as usize].next_sibling = index;
            }
            *last_child = index;
        }
        index
    }

    /// The document element, or an empty node when the part has none.
    pub(super) fn root(&'a self) -> XmlNode<'a> {
        let document = XmlNode {
            tree: self,
            index: 0,
        };
        document.children().next().unwrap_or(document)
    }
}

/// The tag's text inside `xml`. The reader hands out slices of that same string.
fn tag_source<'a>(xml: &'a str, element: &BytesStart<'_>) -> &'a str {
    let name = element.name().0;
    let length = name.len() + element.attributes_raw().len();
    (name.as_ptr() as usize)
        .checked_sub(xml.as_ptr() as usize)
        .and_then(|start| xml.get(start..start.checked_add(length)?))
        .unwrap_or("")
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
            if node.text.is_none() {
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
    fn data(self) -> &'t XmlNodeData<'t> {
        &self.tree.nodes[self.index as usize]
    }

    /// The element's local name.
    pub(super) fn name(self) -> &'t str {
        let data = self.data();
        local(&data.tag[..data.name_len])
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
            if let Some(value) = &node.text {
                text.push_str(value);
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
        let data = self.data();
        let mut attributes = Attributes::new(data.tag, data.name_len);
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
