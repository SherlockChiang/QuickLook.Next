use serde::Serialize;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewReadyDto {
    pub(super) kind: String,
    pub(super) title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) format: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) language: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) office_layout: Option<OfficeLayoutDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) listing: Option<PreviewListingDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) table: Option<PreviewTableDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) markdown: Option<PreviewMarkdownDto>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeLayoutDto {
    pub(super) layout_kind: String,
    pub(super) width: f64,
    pub(super) height: f64,
    /// Pages that can be asked for, whether or not they are in `pages`.
    pub(super) represented_page_count: usize,
    pub(super) total_page_count: usize,
    /// The document was not laid out to its end yet. Any later response has the exact counts.
    #[serde(skip_serializing_if = "is_false")]
    pub(super) total_is_estimate: bool,
    pub(super) page_limit: usize,
    /// Page sizes from the first page on, when they are not all the same.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) page_sizes: Vec<OfficePageSizeDto>,
    pub(super) pages: Vec<OfficePageDto>,
    /// Artwork that several pages share, such as a slide master's.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) layers: Vec<OfficeLayerDto>,
}

/// A run of pages of one size.
#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficePageSizeDto {
    pub(super) count: usize,
    pub(super) width: f64,
    pub(super) height: f64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeLayerDto {
    pub(super) items: Vec<OfficeLayoutItemDto>,
}

#[derive(Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficePageDto {
    pub(super) title: String,
    /// Some artwork or text was omitted to stay within one response.
    #[serde(skip_serializing_if = "is_false")]
    pub(super) simplified: bool,
    pub(super) index: usize,
    pub(super) width: f64,
    pub(super) height: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) background_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) freeze_rows: Option<usize>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) freeze_columns: Option<usize>,
    pub(super) cells: Vec<OfficeCellDto>,
    pub(super) items: Vec<OfficeLayoutItemDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) background_gradient: Option<OfficeGradientDto>,
    /// The entry of `OfficeLayoutDto::layers` drawn below this page's items.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) layer: Option<usize>,
    /// Distances from the page edges to the flowing text: left, top, right, bottom.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) margins: Option<[f64; 4]>,
    /// Text that flows from the top margin. The page grows when it needs more room.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) blocks: Vec<OfficeBlockDto>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) header: Vec<OfficeBlockDto>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) footer: Vec<OfficeBlockDto>,
    /// Distances from the top edge to the header and from the bottom edge to the footer.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) header_footer_distance: Option<[f64; 2]>,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeCellDto {
    pub(super) row: usize,
    pub(super) column: usize,
    pub(super) text: String,
    pub(super) x: f64,
    pub(super) y: f64,
    pub(super) width: f64,
    pub(super) height: f64,
    pub(super) row_span: usize,
    pub(super) column_span: usize,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) number_format: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) fill_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) text_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) horizontal_alignment: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) vertical_alignment: Option<String>,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) bold: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) italic: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) font_size: Option<f64>,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) wrap_text: bool,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeLayoutItemDto {
    pub(super) kind: String,
    pub(super) x: f64,
    pub(super) y: f64,
    pub(super) width: f64,
    pub(super) height: f64,
    #[serde(skip_serializing_if = "is_zero_usize")]
    pub(super) z_index: usize,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) shape: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) placeholder_type: Option<String>,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) bold: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) italic: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) font_size: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) fill_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) stroke_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) image_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) mime_type: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) image_ref: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) image_byte_length: Option<u64>,
    /// Clockwise degrees around the item's centre.
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) rotation: f64,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) flip_horizontal: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) flip_vertical: bool,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) corner_radius: f64,
    /// `F0`/`F1`, then `M`, `L`, `C` and `Z` commands inside the item's own box.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) gradient: Option<OfficeGradientDto>,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) stroke_width: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) stroke_dash: Option<&'static str>,
    /// Fractions cut from the picture's left, top, right and bottom.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) crop: Option<[f64; 4]>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) opacity: Option<f64>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) blocks: Vec<OfficeBlockDto>,
    /// Space between the item's edges and its text: left, top, right, bottom.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) inset: Option<[f64; 4]>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) vertical_alignment: Option<&'static str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) text_direction: Option<&'static str>,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) no_wrap: bool,
    /// Drawn below the page's flowing text.
    #[serde(skip_serializing_if = "is_false")]
    pub(super) behind_text: bool,
}

#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeGradientDto {
    /// Clockwise degrees from left to right; absent for a radial gradient.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) angle: Option<f64>,
    pub(super) stops: Vec<OfficeGradientStopDto>,
}

#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeGradientStopDto {
    pub(super) offset: f64,
    pub(super) color: String,
}

/// One piece of flowing content. Exactly one of the fields is set.
#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeBlockDto {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) paragraph: Option<Box<OfficeParagraphDto>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) table: Option<Box<OfficeTableDto>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) columns: Option<Box<OfficeColumnsDto>>,
    /// Positioned items that take exactly this much room in the flow.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) drawing: Option<Box<OfficeDrawingDto>>,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeDrawingDto {
    pub(super) width: f64,
    /// Zero when the items float over the text that follows.
    pub(super) height: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) alignment: Option<&'static str>,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) indent: f64,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) space_before: f64,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) space_after: f64,
    pub(super) items: Vec<OfficeLayoutItemDto>,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeColumnsDto {
    pub(super) gap: f64,
    pub(super) columns: Vec<Vec<OfficeBlockDto>>,
}

#[derive(Serialize, Clone, Default, PartialEq, Debug)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeRunDto {
    pub(super) text: String,
    pub(super) font_size: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) font: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) highlight: Option<String>,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) bold: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) italic: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) underline: bool,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) strike: bool,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeParagraphDto {
    pub(super) runs: Vec<OfficeRunDto>,
    /// Text a tab stop moves to the middle of the line.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) center_runs: Vec<OfficeRunDto>,
    /// Text a tab stop moves to the end of the line.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) end_runs: Vec<OfficeRunDto>,
    /// Dots lead from the text to `end_runs`.
    #[serde(skip_serializing_if = "is_false")]
    pub(super) leader: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) bullet: Option<OfficeRunDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) alignment: Option<&'static str>,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) left: f64,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) right: f64,
    /// Extra indent of the first line; negative hangs it out to the left.
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) first_line: f64,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) space_before: f64,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) space_after: f64,
    /// Zero keeps the font's own line height.
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) line_height: f64,
    #[serde(skip_serializing_if = "is_false")]
    pub(super) line_height_exact: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) fill_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) borders: Option<OfficeBordersDto>,
}

/// Left, top, right and bottom lines.
pub(super) type OfficeBordersDto = [Option<OfficeBorderDto>; 4];

#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeBorderDto {
    pub(super) color: String,
    pub(super) width: f64,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeTableDto {
    pub(super) column_widths: Vec<f64>,
    pub(super) rows: Vec<OfficeTableRowDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) alignment: Option<&'static str>,
    #[serde(skip_serializing_if = "is_zero_f64")]
    pub(super) indent: f64,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeTableRowDto {
    pub(super) min_height: f64,
    pub(super) cells: Vec<OfficeTableCellDto>,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct OfficeTableCellDto {
    pub(super) column: usize,
    #[serde(skip_serializing_if = "is_one_usize")]
    pub(super) column_span: usize,
    #[serde(skip_serializing_if = "is_one_usize")]
    pub(super) row_span: usize,
    pub(super) padding: [f64; 4],
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) fill_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) borders: Option<OfficeBordersDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) vertical_alignment: Option<&'static str>,
    pub(super) blocks: Vec<OfficeBlockDto>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewListingDto {
    pub(super) root_name: String,
    pub(super) root_path: String,
    pub(super) listing_kind: String,
    pub(super) summary: String,
    pub(super) is_partial: bool,
    /// The folder could not be opened, so nothing is known about its content.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub(super) is_unreadable: bool,
    pub(super) can_preview_entries: bool,
    #[serde(skip_serializing_if = "is_zero_usize")]
    pub(super) encrypted_file_count: usize,
    pub(super) items: Vec<PreviewListingItemDto>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewListingItemDto {
    pub(super) name: String,
    pub(super) path: String,
    pub(super) parent_path: String,
    pub(super) is_folder: bool,
    pub(super) size: i64,
    pub(super) packed_size: i64,
    pub(super) modified_unix: i64,
    #[serde(rename = "type")]
    pub(super) typ: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) native_path: Option<String>,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub(super) is_encrypted: bool,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewTableDto {
    pub(super) format: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) summary: Option<String>,
    pub(super) delimiter: String,
    pub(super) headers: Vec<String>,
    pub(super) rows: Vec<PreviewTableRowDto>,
    pub(super) total_rows: usize,
    pub(super) total_columns: usize,
    pub(super) is_partial: bool,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) sheets: Vec<PreviewTableSheetDto>,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewTableSheetDto {
    pub(super) name: String,
    pub(super) table: PreviewTableDto,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewTableRowDto {
    pub(super) cells: Vec<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewMarkdownDto {
    pub(super) blocks: Vec<PreviewMarkdownBlockDto>,
    pub(super) is_partial: bool,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewMarkdownBlockDto {
    pub(super) kind: String,
    pub(super) level: usize,
    pub(super) text: String,
    pub(super) language: String,
    pub(super) inlines: Vec<PreviewMarkdownInlineDto>,
    pub(super) children: Vec<PreviewMarkdownBlockDto>,
    pub(super) table_headers: Vec<String>,
    pub(super) table_rows: Vec<Vec<String>>,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewMarkdownInlineDto {
    pub(super) kind: String,
    pub(super) text: String,
    pub(super) url: String,
    pub(super) children: Vec<PreviewMarkdownInlineDto>,
}

pub(super) fn to_json<T: Serialize>(value: &T) -> String {
    serde_json::to_string(value).unwrap_or_default()
}

fn is_false(value: &bool) -> bool {
    !*value
}

fn is_zero_usize(value: &usize) -> bool {
    *value == 0
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum ReaderPreviewError {
    Cancelled,
    Io,
    Malformed,
    LengthMismatch,
    LimitExceeded,
}

fn is_zero_f64(value: &f64) -> bool {
    *value == 0.0
}

fn is_one_usize(value: &usize) -> bool {
    *value == 1
}
