//! How the nodes of an XML tree are stored: as positions in the source text, 20 bytes each.
use quick_xml::events::BytesStart;

use super::super::super::MAX_OFFICE_DECOMPRESSED_BYTES;
use super::XmlTree;

pub(super) const NO_NODE: u32 = u32::MAX;
/// Values of `name_len` that mark text instead of an element.
pub(super) const SOURCE_TEXT: u32 = u32::MAX;
pub(super) const DECODED_TEXT: u32 = u32::MAX - 1;

// Positions are 32 bits wide. Replacing invalid UTF-8 can triple the length of a part.
const _: () = assert!(MAX_OFFICE_DECOMPRESSED_BYTES * 3 < DECODED_TEXT as u64);

pub(super) struct XmlNodeData {
    /// Everything between `<` and `>`, or a text, as a range of the source. Text that differs from
    /// its source is in `XmlTree::decoded`, at `start`.
    pub(super) start: u32,
    pub(super) len: u32,
    pub(super) name_len: u32,
    pub(super) first_child: u32,
    pub(super) next_sibling: u32,
}

impl XmlNodeData {
    pub(super) fn new(start: u32, len: u32, name_len: u32) -> Self {
        Self {
            start,
            len,
            name_len,
            first_child: NO_NODE,
            next_sibling: NO_NODE,
        }
    }

    pub(super) fn is_element(&self) -> bool {
        self.name_len < DECODED_TEXT
    }
}

impl XmlTree<'_> {
    /// The source of an element's tag or of a text that needed no decoding.
    pub(super) fn slice(&self, node: &XmlNodeData) -> &str {
        &self.source[node.start as usize..][..node.len as usize]
    }

    /// Where `slice` is in the source. The reader hands out slices of that same string.
    fn position(&self, slice: &str, len: usize) -> Option<(u32, u32)> {
        let start = (slice.as_ptr() as usize).checked_sub(self.source.as_ptr() as usize)?;
        self.source.get(start..start.checked_add(len)?)?;
        Some((start as u32, len as u32))
    }

    pub(super) fn append_tag(&mut self, open: &mut [(u32, u32)], element: &BytesStart<'_>) -> u32 {
        let name = element.name().0;
        let (start, len) = self
            .position(name, name.len() + element.attributes_raw().len())
            .unwrap_or_default();
        self.append(open, start, len, (name.len() as u32).min(len))
    }

    /// Text that differs from `raw` comes as `decoded`.
    pub(super) fn append_text(
        &mut self,
        open: &mut [(u32, u32)],
        raw: &str,
        decoded: Option<String>,
    ) {
        let position = self.position(raw, raw.len()).filter(|_| decoded.is_none());
        if let Some((start, len)) = position {
            self.append(open, start, len, SOURCE_TEXT);
            return;
        }
        self.append(open, self.decoded.len() as u32, 0, DECODED_TEXT);
        self.decoded
            .push(decoded.unwrap_or_else(|| raw.to_string()).into_boxed_str());
    }

    fn append(&mut self, open: &mut [(u32, u32)], start: u32, len: u32, name_len: u32) -> u32 {
        let index = self.nodes.len() as u32;
        self.nodes.push(XmlNodeData::new(start, len, name_len));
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
}
