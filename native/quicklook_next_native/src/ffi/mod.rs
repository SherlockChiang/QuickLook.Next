//! Native C ABI entry points grouped by bounded responsibility.

#![deny(unsafe_op_in_unsafe_fn)]

pub(crate) mod archive_entry;
pub(crate) mod common;
pub(crate) mod contract;
pub(crate) mod database;
pub(crate) mod file_probe;
pub(crate) mod font;
pub(crate) mod handle_container;
pub(crate) mod handle_preview;
pub(crate) mod handle_structured;
pub(crate) mod hero_image;
pub(crate) mod highlight;
pub(crate) mod office_pages;
pub(crate) mod path_preview;
pub(crate) mod pdf_document;
pub(crate) mod raster_packet;
pub(crate) mod routing;
pub(crate) mod static_image;
pub(crate) mod thumbnail;
