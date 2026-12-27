//! What one layout of a document leaves behind for the next. A later window then neither starts at
//! the first page nor runs to the last one again, and still gets the same pages.
use super::super::super::super::types::OfficePageSizeDto;
use super::super::super::package::budgeted_json_length;
use super::super::numbering::Counts;
use super::{PageDraft, Paginator, MAX_CHECKPOINT_BYTES};

/// Pages between two checkpoints. Laying that many out again takes a millisecond or two.
const CHECKPOINT_PAGES: usize = 64;
/// A page model takes a few times the memory of its JSON.
const BYTES_PER_JSON_BYTE: usize = 4;

/// Pagination between two body nodes, with nothing waiting for a later page.
struct Checkpoint {
    section: usize,
    /// The next body node of the section.
    node: usize,
    done_nodes: usize,
    page: PageDraft,
    closed: usize,
    empty_tail: usize,
    sizes: Vec<OfficePageSizeDto>,
    counts: Counts,
    elements_left: usize,
}

#[derive(Default)]
pub(super) struct Checkpoints {
    /// In page order.
    taken: Vec<Checkpoint>,
    bytes: usize,
    /// Closed pages at which the next one is due.
    due: usize,
}

/// The body node a layout starts with.
pub(super) struct Start {
    pub(super) node: usize,
    pub(super) done_nodes: usize,
}

impl Checkpoints {
    /// Takes a checkpoint before this body node if one is due.
    pub(super) fn offer(&mut self, paginator: &Paginator<'_, '_>, node: usize, done_nodes: usize) {
        if paginator.closed < self.due.max(CHECKPOINT_PAGES) {
            return;
        }
        let Some(page) = &paginator.current else {
            return;
        };
        if !paginator.pending.is_empty() || !paginator.columns.is_empty() {
            return;
        }
        // Set before the size check, so that an oversized page is not measured at every node.
        self.due = paginator.closed + CHECKPOINT_PAGES;
        let converter = paginator.document.converter;
        let counts = converter.numbering.counts();
        let bytes = page.estimated_bytes()
            + counts.estimated_bytes()
            + std::mem::size_of_val(paginator.sizes.as_slice())
            + std::mem::size_of::<Checkpoint>();
        if self.bytes + bytes > MAX_CHECKPOINT_BYTES {
            return;
        }
        self.bytes += bytes;
        self.taken.push(Checkpoint {
            section: paginator.section,
            node,
            done_nodes,
            page: page.clone(),
            closed: paginator.closed,
            empty_tail: paginator.empty_tail,
            sizes: paginator.sizes.clone(),
            counts,
            elements_left: converter.package.elements_left(),
        });
    }

    /// Moves a new paginator to the last checkpoint that has all of the window still ahead.
    pub(super) fn resume(&self, paginator: &mut Paginator<'_, '_>) -> Option<Start> {
        let first = paginator.window.first();
        let index = self.taken.partition_point(|point| point.closed <= first);
        let point = &self.taken[index.checked_sub(1)?];
        paginator.section = point.section;
        paginator.current = Some(point.page.clone());
        paginator.closed = point.closed;
        paginator.empty_tail = point.empty_tail;
        paginator.sizes = point.sizes.clone();
        let converter = paginator.document.converter;
        converter.numbering.set_counts(point.counts.clone());
        converter.package.set_elements_left(point.elements_left);
        Some(Start {
            node: point.node,
            done_nodes: point.done_nodes,
        })
    }
}

impl PageDraft {
    fn estimated_bytes(&self) -> usize {
        let items = self.items.iter().map(|(_, items)| items);
        (budgeted_json_length(&self.blocks) + items.map(budgeted_json_length).sum::<usize>())
            * BYTES_PER_JSON_BYTE
    }
}
