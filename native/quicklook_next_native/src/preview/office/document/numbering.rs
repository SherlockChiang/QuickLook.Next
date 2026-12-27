//! Word lists: which marker each numbered paragraph gets.
use std::cell::RefCell;
use std::collections::BTreeMap;

use super::super::drawing_text::{format_number, symbol_text};
use super::super::xml::XmlNode;
use super::styles::{toggle, Styles};

#[derive(Clone, Copy)]
struct List<'a> {
    abstract_id: u32,
    node: XmlNode<'a>,
}

pub(super) struct Marker<'a> {
    pub(super) text: String,
    /// The run properties of the marker.
    pub(super) characters: Option<XmlNode<'a>>,
    /// Whether a tab, a space or nothing follows.
    pub(super) suffix: Suffix,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Suffix {
    Tab,
    Space,
    Nothing,
}

/// How far the lists have counted.
#[derive(Clone, Default)]
pub(super) struct Counts {
    /// The current number of every level, per definition.
    numbers: BTreeMap<u32, [Option<u32>; 9]>,
    /// Lists whose own start value has been used.
    started: BTreeMap<u32, [bool; 9]>,
}

impl Counts {
    pub(super) fn estimated_bytes(&self) -> usize {
        self.numbers.len() * 96 + self.started.len() * 24
    }
}

#[derive(Default)]
pub(super) struct Numbering<'a> {
    definitions: BTreeMap<u32, XmlNode<'a>>,
    lists: BTreeMap<u32, List<'a>>,
    counts: RefCell<Counts>,
}

fn id_of(node: XmlNode<'_>, name: &str) -> Option<u32> {
    node.number(name).map(|value| value.max(0.0) as u32)
}

fn value(node: XmlNode<'_>, name: &str) -> Option<u32> {
    node.child(name).and_then(|node| id_of(node, "val"))
}

fn level_node(parent: XmlNode<'_>, level: usize) -> Option<XmlNode<'_>> {
    parent
        .children()
        .find(|node| node.is("lvl") && id_of(*node, "ilvl") == Some(level as u32))
}

impl<'a> Numbering<'a> {
    pub(super) fn parse(root: Option<XmlNode<'a>>) -> Self {
        let mut numbering = Self::default();
        for node in root.into_iter().flat_map(XmlNode::children) {
            if node.is("abstractNum") {
                if let Some(id) = id_of(node, "abstractNumId") {
                    numbering.definitions.insert(id, node);
                }
            } else if node.is("num") {
                if let (Some(id), Some(abstract_id)) =
                    (id_of(node, "numId"), value(node, "abstractNumId"))
                {
                    numbering.lists.insert(id, List { abstract_id, node });
                }
            }
        }
        numbering
    }

    pub(super) fn counts(&self) -> Counts {
        self.counts.borrow().clone()
    }

    pub(super) fn set_counts(&self, counts: Counts) {
        self.counts.replace(counts);
    }

    /// Follows definitions that only name a list style.
    pub(super) fn link_styles(&mut self, styles: &Styles<'a>) {
        let links = self
            .definitions
            .iter()
            .filter_map(|(id, node)| {
                let style = node.child("numStyleLink")?.attr("val")?;
                let list = self.lists.get(&styles.number_id(&style)?)?;
                Some((*id, *self.definitions.get(&list.abstract_id)?))
            })
            .collect::<Vec<_>>();
        self.definitions.extend(links);
    }

    fn level(&self, id: u32, level: usize) -> Option<XmlNode<'a>> {
        let list = self.lists.get(&id)?;
        let overridden = self
            .level_override(id, level)
            .and_then(|node| level_node(node, level));
        overridden.or_else(|| level_node(*self.definitions.get(&list.abstract_id)?, level))
    }

    fn level_override(&self, id: u32, level: usize) -> Option<XmlNode<'a>> {
        self.lists
            .get(&id)?
            .node
            .children()
            .find(|node| node.is("lvlOverride") && id_of(*node, "ilvl") == Some(level as u32))
    }

    /// The paragraph properties of a level.
    pub(super) fn paragraph(&self, id: u32, level: usize) -> Option<XmlNode<'a>> {
        self.level(id, level)?.child("pPr")
    }

    pub(super) fn level_for_style(&self, id: u32, style: &str) -> Option<usize> {
        (0..9).find(|level| {
            self.level(id, *level)
                .and_then(|node| node.child("pStyle"))
                .and_then(|node| node.attr("val"))
                .is_some_and(|value| value == style)
        })
    }

    /// Counts one paragraph of the list and formats its marker.
    pub(super) fn next(&self, id: u32, level: usize) -> Option<Marker<'a>> {
        let list = self.lists.get(&id)?;
        let node = self.level(id, level)?;
        let start_of = |level: usize| {
            self.level(id, level)
                .and_then(|node| value(node, "start"))
                .unwrap_or(1)
        };
        let mut counts = self.counts.borrow_mut();
        let Counts { numbers, started } = &mut *counts;
        let counters = numbers.entry(list.abstract_id).or_default();
        let started = started.entry(id).or_default();
        let restart = self
            .level_override(id, level)
            .and_then(|node| value(node, "startOverride"))
            .filter(|_| !started[level]);
        started[level] = true;
        counters[level] = Some(match (restart, counters[level]) {
            (Some(start), _) => start,
            (None, Some(number)) => number.saturating_add(1),
            (None, None) => start_of(level),
        });
        for (deeper, counter) in counters.iter_mut().enumerate().skip(level + 1) {
            let restarts_after = self
                .level(id, deeper)
                .and_then(|node| value(node, "lvlRestart"));
            if restarts_after.is_none_or(|after| after != 0 && level < after as usize) {
                *counter = None;
            }
        }

        let format_of = |node: XmlNode<'a>| {
            let format = node.child("numFmt");
            format
                .and_then(|node| node.attr("val"))
                .map_or_else(|| "decimal".to_string(), |value| value.into_owned())
        };
        let characters = node.child("rPr");
        let format = format_of(node);
        let pattern = node
            .child("lvlText")
            .and_then(|node| node.attr("val"))
            .unwrap_or_default();
        let text = if format == "bullet" {
            let font = characters
                .and_then(|node| node.child("rFonts"))
                .and_then(|node| node.attr("ascii").or_else(|| node.attr("hAnsi")));
            symbol_text(&pattern, font.as_deref())
        } else {
            let as_decimal = toggle(node, "isLgl") == Some(true);
            let mut text = String::new();
            let mut rest = pattern.as_ref();
            while let Some(position) = rest.find('%') {
                text.push_str(&rest[..position]);
                rest = &rest[position + 1..];
                let digit = rest.chars().next().and_then(|ch| ch.to_digit(10));
                let Some(source) = digit.filter(|digit| (1..=9).contains(digit)) else {
                    text.push('%');
                    continue;
                };
                rest = &rest[1..];
                let source = source as usize - 1;
                let number = counters[source].unwrap_or_else(|| start_of(source));
                let format = match self.level(id, source) {
                    Some(node) if !as_decimal => format_of(node),
                    _ => "decimal".to_string(),
                };
                text.push_str(&format_number(number, &format));
            }
            text.push_str(rest);
            text
        };
        Some(Marker {
            text: text.chars().take(64).collect(),
            characters,
            suffix: match node
                .child("suff")
                .and_then(|node| node.attr("val"))
                .as_deref()
            {
                Some("space") => Suffix::Space,
                Some("nothing") => Suffix::Nothing,
                _ => Suffix::Tab,
            },
        })
    }
}
