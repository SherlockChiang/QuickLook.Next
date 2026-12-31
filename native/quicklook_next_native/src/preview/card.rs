//! Facts about a file for one card, shown instead of its content.
//!
//! Values are what the file says or plain numbers. The App words, formats, and translates them.

use serde::Serialize;

use super::file_name;
use super::types::to_json;

const MAX_FACT_CHARS: usize = 2_000;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CardPreviewDto<'a> {
    kind: &'a str,
    title: String,
    card: PreviewCard,
}

#[derive(Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub(super) struct PreviewCard {
    /// What the file calls itself. Empty when it says nothing.
    #[serde(skip_serializing_if = "String::is_empty")]
    name: String,
    /// What sort of file of its kind this is, such as a library among executables.
    #[serde(skip_serializing_if = "str::is_empty")]
    variant: &'static str,
    /// A picture of the font's letters can be asked for.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    letter_sample: bool,
    facts: Vec<PreviewFact>,
    technical: Vec<PreviewFact>,
}

#[derive(Serialize)]
struct PreviewFact {
    id: &'static str,
    value: String,
}

impl PreviewCard {
    pub(super) fn new(name: &str, variant: &'static str) -> Self {
        Self {
            name: bounded_line(name),
            variant,
            ..Self::default()
        }
    }

    pub(super) fn with_letter_sample(mut self, available: bool) -> Self {
        self.letter_sample = available;
        self
    }

    /// Adds one of the few facts that are always in view. Empty values are left out.
    pub(super) fn fact(&mut self, id: &'static str, value: impl AsRef<str>) {
        push_fact(&mut self.facts, id, value.as_ref());
    }

    /// Adds a fact that is only shown on request. An `id` the App does not know is its own label.
    pub(super) fn technical(&mut self, id: &'static str, value: impl AsRef<str>) {
        push_fact(&mut self.technical, id, value.as_ref());
    }

    pub(super) fn file_facts(&mut self, size: i64, modified_unix: i64) {
        self.fact("size", size.max(0).to_string());
        if modified_unix > 0 {
            self.fact("modified", modified_unix.to_string());
        }
    }

    pub(super) fn into_json(self, kind: &str, title: String) -> String {
        to_json(&CardPreviewDto {
            kind,
            title,
            card: self,
        })
    }
}

/// The card of a file nothing more is known about.
pub(super) fn render_file_card(path: &str, kind: &str, size: i64, modified_unix: i64) -> String {
    let mut card = PreviewCard::default();
    card.file_facts(size, modified_unix);
    card.into_json(kind, file_name(path).to_string())
}

fn push_fact(facts: &mut Vec<PreviewFact>, id: &'static str, value: &str) {
    let value = bounded_line(value);
    if !value.is_empty() {
        facts.push(PreviewFact { id, value });
    }
}

/// One line without control characters: names in files may hold line breaks and worse, such as marks
/// that turn the reading direction around.
fn bounded_line(value: &str) -> String {
    let mut line = String::new();
    let mut pending_space = false;
    let mut length = 0usize;
    for character in value.chars() {
        if matches!(character, '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}')
        {
            continue;
        }
        if character.is_whitespace() || character.is_control() {
            pending_space = !line.is_empty();
            continue;
        }
        if length >= MAX_FACT_CHARS {
            line.push('…');
            break;
        }
        if std::mem::take(&mut pending_space) {
            line.push(' ');
            length += 1;
        }
        line.push(character);
        length += 1;
    }
    line
}

#[cfg(test)]
mod tests {
    use super::{bounded_line, render_file_card, PreviewCard, MAX_FACT_CHARS};

    #[test]
    fn card_leaves_out_what_the_file_does_not_say() {
        let mut card = PreviewCard::new("  Paint\r\n\0tool ", "application");
        card.fact("publisher", " \0 ");
        card.fact("version", "1.2");
        card.technical("Sections", "4");
        card.file_facts(12, 0);

        let json: serde_json::Value =
            serde_json::from_str(&card.into_json("executable", "paint.exe".to_string())).unwrap();

        assert_eq!(json["kind"], "executable");
        assert_eq!(json["title"], "paint.exe");
        assert_eq!(json["card"]["name"], "Paint tool");
        assert_eq!(json["card"]["variant"], "application");
        assert!(json["card"].get("letterSample").is_none());
        assert_eq!(
            json["card"]["facts"],
            serde_json::json!([
                { "id": "version", "value": "1.2" },
                { "id": "size", "value": "12" }
            ])
        );
        assert_eq!(
            json["card"]["technical"],
            serde_json::json!([{ "id": "Sections", "value": "4" }])
        );
        assert!(json.get("text").is_none());
    }

    #[test]
    fn card_values_are_bounded_single_lines() {
        assert_eq!(bounded_line("a\u{2028}b\tc\u{7}d\u{202E}e"), "a b c de");
        let long = bounded_line(&"字".repeat(MAX_FACT_CHARS + 50));
        assert_eq!(long.chars().count(), MAX_FACT_CHARS + 1);
        assert!(long.ends_with('…'));
    }

    #[test]
    fn unknown_files_get_a_card_of_their_file_facts() {
        let json: serde_json::Value =
            serde_json::from_str(&render_file_card(r"C:\files\data.bin", "binary", 7, 1_700))
                .unwrap();

        assert_eq!(json["title"], "data.bin");
        assert!(json["card"].get("name").is_none());
        assert_eq!(json["card"]["facts"][0]["value"], "7");
        assert_eq!(json["card"]["facts"][1]["id"], "modified");
        assert_eq!(json["card"]["facts"][1]["value"], "1700");
    }
}
