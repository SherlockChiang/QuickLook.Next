//! Converts Word tables with their styles.
use super::super::super::super::types::{
    OfficeBlockDto, OfficeBorderDto, OfficeLayoutItemDto, OfficeTableCellDto, OfficeTableDto,
    OfficeTableRowDto,
};
use super::super::super::super::OfficeResult;
use super::super::super::geometry::round;
use super::super::super::theme::Color;
use super::super::super::xml::XmlNode;
use super::super::measure::row_height;
use super::super::styles::{
    cell_padding, dips, overlay_border, BorderSetting, TablePart, TableStyle, TABLE_BORDERS,
};
use super::{flow_children, Converter, PageGeometry, Piece, Scope};

const MAX_TABLE_ROWS: usize = 2_000;
const MAX_TABLE_COLUMNS: usize = 63;

impl Converter<'_> {
    pub(super) fn table(
        &self,
        node: XmlNode<'_>,
        scope: &Scope<'_>,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        let properties = node.child("tblPr");
        let style_id = properties
            .and_then(|node| node.child("tblStyle"))
            .and_then(|node| node.attr("val"));
        let style = self.styles.table(style_id.as_deref());
        let look = TableLook::parse(properties.and_then(|node| node.child("tblLook")));
        let own_borders = self.theme.borders(
            properties.and_then(|node| node.child("tblBorders")),
            TABLE_BORDERS,
        );
        let own_padding = cell_padding(properties.and_then(|node| node.child("tblCellMar")));

        let source_rows = flow_children(node)
            .into_iter()
            .filter(|row| row.is("tr"))
            .take(MAX_TABLE_ROWS)
            .collect::<Vec<_>>();
        let mut widths = column_widths(node, &source_rows, scope.width);
        if widths.is_empty() {
            return Ok(());
        }
        let total: f64 = widths.iter().sum();
        let preferred = properties
            .and_then(|node| node.child("tblW"))
            .and_then(|node| {
                let value = node.number("w")?;
                match node.attr("type").as_deref() {
                    Some("pct") => Some(scope.width * value / 5_000.0),
                    _ => None,
                }
            });
        // Files from other programs may leave a grid far wider than the page.
        let target = preferred
            .filter(|value| *value > 16.0)
            .unwrap_or(total)
            .min(scope.width * 1.35);
        if total > 0.0 && (total - target).abs() > 1.0 {
            for width in &mut widths {
                *width *= target / total;
            }
        }

        let row_count = source_rows.len();
        let mut rows: Vec<OfficeTableRowDto> = Vec::with_capacity(row_count.min(256));
        let mut breaks = Vec::new();
        let mut header_rows = 0;
        // The cell each column's vertical merge started in: row, cell.
        let mut merges: Vec<Option<(usize, usize)>> = vec![None; widths.len()];
        for (row_index, row) in source_rows.iter().enumerate() {
            self.office.check_cancelled()?;
            if !self.package.take_element() {
                break;
            }
            let row_properties = row.child("trPr");
            let setting = |name: &str| row_properties.and_then(|node| node.child(name));
            let is_header = row_properties
                .is_some_and(|node| super::super::styles::toggle(node, "tblHeader") == Some(true));
            if is_header && header_rows == row_index {
                header_rows += 1;
            }
            let mut column = setting("gridBefore")
                .and_then(|node| node.number("val"))
                .map_or(0, |value| value.max(0.0) as usize);
            let mut cells = Vec::new();
            for cell in flow_children(*row).into_iter().filter(|cell| cell.is("tc")) {
                if column >= widths.len() {
                    break;
                }
                let cell_properties = cell.child("tcPr");
                let span = cell_properties
                    .and_then(|node| node.child("gridSpan"))
                    .and_then(|node| node.number("val"))
                    .map_or(1, |value| value.max(1.0) as usize)
                    .min(widths.len() - column);
                let merge = cell_properties.and_then(|node| node.child("vMerge"));
                let starts_merge =
                    merge.is_some_and(|node| node.attr("val").as_deref() == Some("restart"));
                if merge.is_some() && !starts_merge {
                    if let Some((start_row, start_cell)) = merges[column] {
                        if let Some(cell) = rows
                            .get_mut(start_row)
                            .and_then(|row| row.cells.get_mut(start_cell))
                        {
                            cell.row_span = row_index - start_row + 1;
                            column += span;
                            continue;
                        }
                    }
                }
                merges[column] = starts_merge.then_some((row_index, cells.len()));
                let position = CellPosition {
                    row: row_index,
                    rows: row_count,
                    column,
                    span,
                    columns: widths.len(),
                };
                let table = TableFormat {
                    style: &style,
                    look,
                    borders: &own_borders,
                    padding: &own_padding,
                };
                let width = widths[column..column + span].iter().sum();
                cells.push(self.cell(cell, table, position, width, scope)?);
                column += span;
            }
            breaks.push(scope.page.is_some() && row.descendant("lastRenderedPageBreak").is_some());
            let height = setting("trHeight");
            rows.push(OfficeTableRowDto {
                min_height: round(
                    height
                        .and_then(|node| dips(node, "val"))
                        .unwrap_or(0.0)
                        .max(0.0),
                ),
                cells,
            });
        }
        if rows.is_empty() {
            return Ok(());
        }
        let alignment = properties
            .and_then(|node| node.child("jc"))
            .and_then(|node| node.attr("val"))
            .and_then(|value| match value.as_ref() {
                "center" => Some("center"),
                "right" | "end" => Some("right"),
                _ => None,
            });
        let indent = properties
            .and_then(|node| node.child("tblInd"))
            .and_then(|node| dips(node, "w"));
        let total: f64 = widths.iter().sum();
        let table = OfficeTableDto {
            column_widths: widths.into_iter().map(round).collect(),
            rows,
            alignment,
            indent: round(indent.unwrap_or(0.0)),
        };
        if let Some(page) = scope.page.filter(|_| scope.origin.is_none()) {
            let position = properties.and_then(|node| node.child("tblpPr"));
            if let Some(item) =
                position.and_then(|node| table_at_page_bottom(node, &table, total, page))
            {
                pieces.push(Piece::PageItems {
                    order: 0.0,
                    items: vec![item],
                    mirror: 0.0,
                });
                return Ok(());
            }
        }
        pieces.push(Piece::Table {
            table,
            breaks,
            header_rows: if header_rows < row_count {
                header_rows
            } else {
                0
            },
        });
        Ok(())
    }

    fn cell(
        &self,
        node: XmlNode<'_>,
        table: TableFormat<'_>,
        position: CellPosition,
        width: f64,
        scope: &Scope<'_>,
    ) -> OfficeResult<OfficeTableCellDto> {
        let properties = node.child("tcPr");
        let (mut part, mut borders) = table.part(position);
        if let Some(fill) = properties.and_then(|node| self.theme.shading(node)) {
            part.fill = Some(fill);
        }
        let own_borders = self.theme.borders(
            properties.and_then(|node| node.child("tcBorders")),
            [&["left", "start"], &["top"], &["right", "end"], &["bottom"]],
        );
        for (border, over) in borders.iter_mut().zip(&own_borders) {
            overlay_border(border, over);
        }
        let own_padding = cell_padding(properties.and_then(|node| node.child("tcMar")));
        let defaults = [7.2, 0.0, 7.2, 0.0];
        let mut padding = [0.0; 4];
        for (side, padding) in padding.iter_mut().enumerate() {
            *padding = round(
                own_padding[side]
                    .or(table.padding[side])
                    .or(part.padding[side])
                    .unwrap_or(defaults[side]),
            );
        }
        let inner = Scope {
            width: (width - padding[0] - padding[2]).max(8.0),
            page: None,
            origin: None,
            table: Some(&part),
            depth: scope.depth + 1,
            ..*scope
        };
        let (blocks, _) = self.container(node, &inner)?;
        let borders = borders.map(Option::flatten);
        Ok(OfficeTableCellDto {
            column: position.column,
            column_span: position.span,
            row_span: 1,
            padding,
            fill_color: part.fill.flatten().map(Color::hex),
            borders: borders
                .iter()
                .any(Option::<OfficeBorderDto>::is_some)
                .then_some(borders),
            vertical_alignment: properties
                .and_then(|node| node.child("vAlign"))
                .and_then(|node| node.attr("val"))
                .and_then(|value| match value.as_ref() {
                    "center" => Some("center"),
                    "bottom" => Some("bottom"),
                    _ => None,
                }),
            blocks,
        })
    }
}

/// A floating table that Word keeps at the bottom of its page, away from the text around it.
fn table_at_page_bottom(
    position: XmlNode<'_>,
    table: &OfficeTableDto,
    width: f64,
    page: PageGeometry,
) -> Option<OfficeLayoutItemDto> {
    if position.attr("tblpYSpec").as_deref() != Some("bottom") {
        return None;
    }
    let mut table = table.clone();
    table.alignment = None;
    table.indent = 0.0;
    let height = table
        .rows
        .iter()
        .map(|row| row_height(&table, row).max(row.min_height))
        .sum::<f64>();
    if height > page.text_height() * 0.5 {
        return None;
    }
    let from_page = |name: &str| position.attr(name).as_deref() == Some("page");
    let (start, length) = if from_page("horzAnchor") {
        (0.0, page.width)
    } else {
        (page.margins[0], page.text_width())
    };
    let x = match position.attr("tblpXSpec").as_deref() {
        Some("center") => start + (length - width) / 2.0,
        Some("right" | "outside") => start + length - width,
        Some(_) => start,
        None => start + dips(position, "tblpX").unwrap_or(0.0),
    };
    let bottom = if from_page("vertAnchor") {
        page.height
    } else {
        page.height - page.margins[3]
    };
    Some(OfficeLayoutItemDto {
        kind: "table".to_string(),
        x: round(x),
        y: round(bottom - height),
        width: round(width),
        height: round(height),
        blocks: vec![OfficeBlockDto {
            table: Some(Box::new(table)),
            ..OfficeBlockDto::default()
        }],
        ..OfficeLayoutItemDto::default()
    })
}

fn column_widths(node: XmlNode<'_>, rows: &[XmlNode<'_>], available: f64) -> Vec<f64> {
    let grid = node
        .child("tblGrid")
        .into_iter()
        .flat_map(XmlNode::children)
        .filter(|column| column.is("gridCol"))
        .map(|column| dips(column, "w").unwrap_or(0.0).max(0.0))
        .take(MAX_TABLE_COLUMNS)
        .collect::<Vec<_>>();
    let cell_span = |cell: XmlNode<'_>| {
        cell.path(&["tcPr", "gridSpan"])
            .and_then(|node| node.number("val"))
            .map_or(1, |value| (value.max(1.0) as usize).min(MAX_TABLE_COLUMNS))
    };
    let needed = rows
        .iter()
        .take(64)
        .map(|row| {
            flow_children(*row)
                .into_iter()
                .filter(|cell| cell.is("tc"))
                .map(cell_span)
                .sum::<usize>()
        })
        .max()
        .unwrap_or(0)
        .min(MAX_TABLE_COLUMNS);
    if grid.len() >= needed && grid.iter().sum::<f64>() > 8.0 {
        return grid.into_iter().map(|width| width.max(1.0)).collect();
    }
    // Without a usable grid the cells of the first full row decide.
    let from_cells = rows.iter().find_map(|row| {
        let widths = flow_children(*row)
            .into_iter()
            .filter(|cell| cell.is("tc"))
            .map(|cell| {
                (cell_span(cell) == 1)
                    .then(|| cell.path(&["tcPr", "tcW"]))
                    .flatten()
                    .filter(|node| node.attr("type").as_deref() != Some("pct"))
                    .and_then(|node| dips(node, "w"))
                    .filter(|width| *width > 1.0)
            })
            .collect::<Option<Vec<_>>>()?;
        (widths.len() == needed).then_some(widths)
    });
    from_cells.unwrap_or_else(|| vec![available / needed.max(1) as f64; needed])
}

#[derive(Clone, Copy)]
struct TableLook {
    first_row: bool,
    last_row: bool,
    first_column: bool,
    last_column: bool,
    row_bands: bool,
    column_bands: bool,
}

impl TableLook {
    fn parse(node: Option<XmlNode<'_>>) -> Self {
        let bits = node
            .and_then(|node| node.attr("val"))
            .and_then(|value| u32::from_str_radix(&value, 16).ok())
            .unwrap_or(0x04A0);
        let flag = |name: &str, bit: u32| {
            node.and_then(|node| node.flag(name))
                .unwrap_or(bits & bit != 0)
        };
        Self {
            first_row: flag("firstRow", 0x20),
            last_row: flag("lastRow", 0x40),
            first_column: flag("firstColumn", 0x80),
            last_column: flag("lastColumn", 0x100),
            row_bands: !flag("noHBand", 0x200),
            column_bands: !flag("noVBand", 0x400),
        }
    }
}

#[derive(Clone, Copy)]
struct CellPosition {
    row: usize,
    rows: usize,
    column: usize,
    span: usize,
    columns: usize,
}

#[derive(Clone, Copy)]
struct TableFormat<'t> {
    style: &'t TableStyle,
    look: TableLook,
    borders: &'t [BorderSetting; 6],
    padding: &'t [Option<f64>; 4],
}

impl TableFormat<'_> {
    /// Formatting of one cell from the table style, and its four edges.
    fn part(&self, at: CellPosition) -> (TablePart, [BorderSetting; 4]) {
        let look = self.look;
        let is_first_row = look.first_row && at.row == 0;
        let is_last_row = look.last_row && at.row + 1 == at.rows && at.rows > 1;
        let is_first_column = look.first_column && at.column == 0;
        let is_last_column = look.last_column && at.column + at.span == at.columns;
        let body_row = at.row.saturating_sub(usize::from(look.first_row));
        let body_column = at.column.saturating_sub(usize::from(look.first_column));
        let in_body = !is_first_row && !is_last_row;
        let names = [
            (look.column_bands && in_body).then(|| {
                if body_column.is_multiple_of(2) {
                    "band1Vert"
                } else {
                    "band2Vert"
                }
            }),
            (look.row_bands && in_body).then(|| {
                if body_row.is_multiple_of(2) {
                    "band1Horz"
                } else {
                    "band2Horz"
                }
            }),
            is_first_column.then_some("firstCol"),
            is_last_column.then_some("lastCol"),
            is_first_row.then_some("firstRow"),
            is_last_row.then_some("lastRow"),
            (is_first_row && is_first_column).then_some("nwCell"),
            (is_first_row && is_last_column).then_some("neCell"),
        ];
        let mut part = self.style.whole.clone();
        let mut borders: [BorderSetting; 4] = Default::default();
        let on_edge = [
            at.column == 0,
            at.row == 0,
            at.column + at.span == at.columns,
            at.row + 1 == at.rows,
        ];
        let mut apply = |source: &[BorderSetting; 6], on_edge: [bool; 4]| {
            for (side, border) in borders.iter_mut().enumerate() {
                let line = if on_edge[side] {
                    &source[side]
                } else if side % 2 == 0 {
                    &source[5]
                } else {
                    &source[4]
                };
                overlay_border(border, line);
            }
        };
        apply(&self.style.whole.borders, on_edge);
        apply(self.borders, on_edge);
        for name in names.into_iter().flatten() {
            let Some(over) = self.style.parts.get(name) else {
                continue;
            };
            part.overlay(over);
            // A row part ends at the table's sides; a column part at its top and bottom.
            let is_column = name.ends_with("Col") || name.ends_with("Vert");
            let edges = if is_column {
                [true, at.row == 0, true, at.row + 1 == at.rows]
            } else {
                [
                    at.column == 0,
                    true,
                    at.column + at.span == at.columns,
                    true,
                ]
            };
            apply(&over.borders, edges);
        }
        (part, borders)
    }
}
