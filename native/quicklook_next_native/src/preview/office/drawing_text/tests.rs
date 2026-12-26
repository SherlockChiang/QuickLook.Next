use super::{format_number, numbered_marker, push_run, symbol_text, text_width, CharacterStyle};

#[test]
fn numbers_follow_office_formats() {
    for (value, format, expected) in [
        (4, "decimal", "4"),
        (4, "decimalZero", "04"),
        (28, "lowerLetter", "bb"),
        (4, "upperRoman", "IV"),
        (1994, "lowerRoman", "mcmxciv"),
        (21, "chineseCounting", "二十一"),
    ] {
        assert_eq!(format_number(value, format), expected, "{format}");
    }
    assert_eq!(numbered_marker("arabicPeriod", 3), "3.");
    assert_eq!(numbered_marker("alphaLcParenBoth", 2), "(b)");
    assert_eq!(numbered_marker("romanUcPeriod", 9), "IX.");
}

#[test]
fn symbol_fonts_map_to_characters_every_system_has() {
    assert_eq!(symbol_text("\u{F0B7}", Some("Symbol")), "•");
    assert_eq!(symbol_text("\u{F0A7}", Some("Wingdings")), "▪");
    assert_eq!(symbol_text("\u{F0A4}", Some("Wingdings 2")), "□");
    assert_eq!(symbol_text("\u{F07D}", Some("Wingdings 3")), "▶");
    assert_eq!(symbol_text("–", Some("Arial")), "–");
}

#[test]
fn runs_with_one_style_join() {
    let style = CharacterStyle::default();
    let bold = CharacterStyle {
        bold: Some(true),
        ..CharacterStyle::default()
    };
    let mut runs = Vec::new();
    push_run(&mut runs, style.run("One ", 1.0));
    push_run(&mut runs, style.run("two", 1.0));
    push_run(&mut runs, bold.run("three", 1.0));

    assert_eq!(runs.len(), 2);
    assert_eq!(runs[0].text, "One two");
    assert!(runs[1].bold);
}

#[test]
fn text_width_counts_east_asian_characters_as_full_width() {
    assert_eq!(text_width("中文", 20.0), 40.0);
    assert!(text_width("ab", 20.0) < 30.0);
    assert_eq!(text_width("", 20.0), 0.0);
}

#[test]
fn small_capitals_only_shrink_lowercase_letters() {
    let style = CharacterStyle {
        size: Some(20.0),
        small_capitals: Some(true),
        ..CharacterStyle::default()
    };
    let runs = style.runs("New Work", 1.0);
    let parts = runs
        .iter()
        .map(|run| (run.text.as_str(), run.font_size < runs[0].font_size))
        .collect::<Vec<_>>();
    assert_eq!(
        parts,
        [("N", false), ("EW", true), (" W", false), ("ORK", true)]
    );
}
