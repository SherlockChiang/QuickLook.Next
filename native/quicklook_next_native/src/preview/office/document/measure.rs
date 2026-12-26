//! Rough text measurement. It only decides where pages break; the App lays the text out.
use super::super::super::types::{
    OfficeBlockDto, OfficeParagraphDto, OfficeRunDto, OfficeTableDto, OfficeTableRowDto,
};
use super::super::drawing_text::text_width;
use super::super::theme::font_line_factor;

pub(super) fn runs_width(runs: &[OfficeRunDto]) -> f64 {
    runs.iter()
        .map(|run| text_width(&run.text, run.font_size) * if run.bold { 1.06 } else { 1.0 })
        .sum()
}

pub(super) fn natural_line_height(runs: &[OfficeRunDto]) -> f64 {
    runs.iter()
        .map(|run| run.font_size * font_line_factor(run.font.as_deref()))
        .fold(0.0, f64::max)
}

pub(super) fn paragraph_height(paragraph: &OfficeParagraphDto, width: f64) -> f64 {
    let available = (width - paragraph.left - paragraph.right).max(16.0);
    let mut lines = 1.0;
    let mut position = if paragraph.bullet.is_some() {
        0.0
    } else {
        paragraph.first_line
    };
    for run in &paragraph.runs {
        for (index, part) in run.text.split('\n').enumerate() {
            if index > 0 {
                lines += 1.0;
                position = 0.0;
            }
            position += text_width(part, run.font_size) * if run.bold { 1.06 } else { 1.0 };
            // A last line that just touches the edge still fits.
            while position > available * 1.005 {
                position -= available;
                lines += 1.0;
            }
        }
    }
    let natural =
        natural_line_height(&paragraph.runs).max(natural_line_height(&paragraph.end_runs));
    let line = if paragraph.line_height_exact {
        paragraph.line_height
    } else {
        natural.max(paragraph.line_height)
    };
    paragraph.space_before + paragraph.space_after + lines * line
}

pub(super) fn row_height(table: &OfficeTableDto, row: &OfficeTableRowDto) -> f64 {
    row.cells
        .iter()
        .filter(|cell| cell.row_span <= 1)
        .map(|cell| {
            let width: f64 = table
                .column_widths
                .iter()
                .skip(cell.column)
                .take(cell.column_span.max(1))
                .sum();
            let width = width - cell.padding[0] - cell.padding[2];
            blocks_height(&cell.blocks, width) + cell.padding[1] + cell.padding[3]
        })
        .fold(row.min_height, f64::max)
}

pub(super) fn block_height(block: &OfficeBlockDto, width: f64) -> f64 {
    if let Some(paragraph) = &block.paragraph {
        return paragraph_height(paragraph, width);
    }
    if let Some(table) = &block.table {
        return table.rows.iter().map(|row| row_height(table, row)).sum();
    }
    if let Some(drawing) = &block.drawing {
        return drawing.space_before + drawing.height + drawing.space_after;
    }
    block.columns.as_ref().map_or(0.0, |columns| {
        let count = columns.columns.len().max(1) as f64;
        let width = (width - columns.gap * (count - 1.0)) / count;
        columns
            .columns
            .iter()
            .map(|blocks| blocks_height(blocks, width))
            .fold(0.0, f64::max)
    })
}

pub(super) fn blocks_height(blocks: &[OfficeBlockDto], width: f64) -> f64 {
    blocks.iter().map(|block| block_height(block, width)).sum()
}
