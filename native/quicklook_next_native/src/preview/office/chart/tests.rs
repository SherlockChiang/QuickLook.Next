use super::super::super::types::OfficeLayoutItemDto;
use super::super::super::OfficeContext;
use super::super::shapes::Frame;
use super::super::theme::{ColorMap, Palette, Theme};
use super::super::xml::XmlTree;
use super::render;

fn chart(plot: &str, legend: &str) -> Vec<OfficeLayoutItemDto> {
    styled_chart("", plot, legend)
}

fn styled_chart(style: &str, plot: &str, legend: &str) -> Vec<OfficeLayoutItemDto> {
    let mut context = OfficeContext::new(None);
    let xml = format!(
        "<c:chartSpace>{style}<c:chart><c:plotArea>{plot}</c:plotArea>{legend}</c:chart></c:chartSpace>"
    );
    let tree = XmlTree::parse(&mut context, &xml).expect("chart tree");
    let theme = Theme::default();
    let map = ColorMap::default();
    let palette = Palette {
        theme: &theme,
        map: &map,
        placeholder: None,
    };
    let frame = Frame {
        x: 10.0,
        y: 20.0,
        width: 400.0,
        height: 300.0,
        ..Frame::default()
    };
    render(tree.root(), palette, frame)
}

fn series(name: &str, values: &[&str]) -> String {
    let points = |values: &[&str]| {
        values
            .iter()
            .enumerate()
            .map(|(index, value)| format!(r#"<c:pt idx="{index}"><c:v>{value}</c:v></c:pt>"#))
            .collect::<String>()
    };
    format!(
        r#"<c:ser><c:tx><c:strRef><c:strCache><c:pt idx="0"><c:v>{name}</c:v></c:pt></c:strCache></c:strRef></c:tx>
           <c:spPr><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></c:spPr>
           <c:cat><c:strRef><c:strCache>{}</c:strCache></c:strRef></c:cat><c:val><c:numRef><c:numCache>{}</c:numCache></c:numRef></c:val></c:ser>"#,
        points(&["East", "West"]),
        points(values)
    )
}

fn labels(items: &[OfficeLayoutItemDto]) -> Vec<&str> {
    items
        .iter()
        .flat_map(|item| &item.blocks)
        .filter_map(|block| block.paragraph.as_ref())
        .flat_map(|paragraph| &paragraph.runs)
        .map(|run| run.text.as_str())
        .collect()
}

#[test]
fn column_charts_draw_bars_axes_and_legend() {
    let items = chart(
        &format!(
            r#"<c:barChart><c:barDir val="col"/><c:grouping val="clustered"/>{}</c:barChart>"#,
            series("Sales", &["10", "20"])
        ),
        r#"<c:legend><c:legendPos val="r"/></c:legend>"#,
    );

    let bars = items
        .iter()
        .find(|item| item.fill_color.as_deref() == Some("#FF0000") && item.path.is_some())
        .and_then(|item| item.path.as_deref())
        .expect("one path for all bars of a series");
    let bars = bars.split('M').skip(1).collect::<Vec<_>>();
    assert_eq!(bars.len(), 2);
    let height = |bar: &str| {
        let heights = bar
            .trim_end_matches('Z')
            .split('L')
            .map(|point| {
                point
                    .split_once(',')
                    .expect("point")
                    .1
                    .parse::<f64>()
                    .expect("y")
            })
            .collect::<Vec<_>>();
        heights.iter().copied().fold(f64::MIN, f64::max)
            - heights.iter().copied().fold(f64::MAX, f64::min)
    };
    assert!((height(bars[1]) / height(bars[0]) - 2.0).abs() < 0.05);
    let labels = labels(&items);
    for label in ["East", "West", "Sales", "0", "20"] {
        assert!(labels.contains(&label), "{label} in {labels:?}");
    }
    for item in &items {
        assert!(item.x >= 9.0 && item.y >= 19.0);
        assert!(item.x + item.width <= 411.0 && item.y + item.height <= 321.0);
    }
}

#[test]
fn pie_charts_draw_one_slice_per_value() {
    let items = chart(
        &format!("<c:pieChart>{}</c:pieChart>", series("Share", &["1", "3"])),
        "",
    );

    let slices = items
        .iter()
        .filter(|item| item.fill_color.is_some() && item.path.is_some());
    assert_eq!(slices.count(), 2);
}

#[test]
fn charts_without_usable_values_draw_nothing_harmful() {
    for values in [
        vec!["nan", "inf"],
        vec!["1e308", "-1e308"],
        vec![],
        vec!["0", "0"],
    ] {
        for kind in [
            "barChart",
            "lineChart",
            "areaChart",
            "pieChart",
            "doughnutChart",
            "scatterChart",
        ] {
            let items = chart(
                &format!("<c:{kind}>{}</c:{kind}>", series("Odd", &values)),
                "",
            );
            for item in &items {
                assert!([item.x, item.y, item.width, item.height]
                    .iter()
                    .all(|value| value.is_finite()));
                assert!(!item.path.as_deref().unwrap_or("").contains(['n', 'i']));
            }
        }
    }
}

#[test]
fn chart_styles_choose_the_colors_of_plain_series() {
    let plain = series("Sales", &["10", "20"]).replace(
        r#"<a:solidFill><a:srgbClr val="FF0000"/></a:solidFill>"#,
        "",
    );
    let plot = format!(r#"<c:barChart><c:barDir val="col"/>{plain}{plain}</c:barChart>"#);
    let fills = |style: &str| {
        styled_chart(style, &plot, "")
            .into_iter()
            .filter(|item| item.path.is_some())
            .filter_map(|item| item.fill_color)
            .collect::<Vec<_>>()
    };
    let colorful = fills("");
    assert_eq!(colorful.len(), 2);
    assert_eq!(fills(r#"<c:style val="2"/>"#), colorful);
    let wrapped = r#"<mc:AlternateContent><mc:Choice Requires="c14"><c14:style val="101"/></mc:Choice><mc:Fallback><c:style val="1"/></mc:Fallback></mc:AlternateContent>"#;
    let greys = fills(wrapped);
    assert_eq!(greys, fills(r#"<c:style val="1"/>"#));
    assert!(greys
        .iter()
        .all(|color| color[1..3] == color[3..5] && color[3..5] == color[5..7]));
    let shades = fills(r#"<c:style val="7"/>"#);
    assert_ne!(shades, colorful);
    assert_ne!(shades[0], shades[1]);
}
