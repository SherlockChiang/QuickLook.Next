//! DrawingML shape outlines as simple primitives or bounded path data in the shape's own box.
use std::collections::BTreeMap;
use std::f64::consts::PI;
use std::fmt::Write;

use super::xml::XmlNode;

#[cfg(test)]
mod tests;

const MAX_PATH_COMMANDS: usize = 6_000;
/// The App refuses longer paths.
const MAX_PATH_CHARS: usize = 256 * 1024;
const MAX_PATH_COORDINATE: f64 = 100_000.0;
const MAX_GUIDES: usize = 512;

#[derive(Clone, Debug, PartialEq)]
pub(super) enum Outline {
    Rectangle,
    /// Corner radius.
    Rounded(f64),
    Ellipse,
    /// Corner to corner; the shape's flips pick the diagonal.
    Line,
    /// An open or closed path. Coordinates already fit the shape's width and height.
    Path {
        data: String,
        open: bool,
    },
}

/// Path data in the XAML mini-language: a fill rule, then `M`, `L`, `C` and `Z` with numbers.
struct PathBuilder {
    data: String,
    commands: usize,
    current: (f64, f64),
}

impl PathBuilder {
    fn new(even_odd: bool) -> Self {
        Self {
            data: if even_odd { "F0" } else { "F1" }.to_string(),
            commands: 0,
            current: (0.0, 0.0),
        }
    }

    fn push(&mut self, command: char, points: &[(f64, f64)]) {
        if self.commands >= MAX_PATH_COMMANDS
            || self.data.len() + 80 > MAX_PATH_CHARS
            || points.iter().any(|(x, y)| !x.is_finite() || !y.is_finite())
        {
            return;
        }
        self.commands += 1;
        self.data.push(command);
        for (index, (x, y)) in points.iter().enumerate() {
            if index > 0 {
                self.data.push(' ');
            }
            let fit = |value: f64| round(value.clamp(-MAX_PATH_COORDINATE, MAX_PATH_COORDINATE));
            let _ = write!(self.data, "{},{}", fit(*x), fit(*y));
        }
        if let Some(last) = points.last() {
            self.current = *last;
        }
    }

    fn move_to(&mut self, x: f64, y: f64) {
        self.push('M', &[(x, y)]);
    }

    fn line_to(&mut self, x: f64, y: f64) {
        self.push('L', &[(x, y)]);
    }

    fn close(&mut self) {
        self.push('Z', &[]);
    }

    fn polygon(&mut self, points: &[(f64, f64)]) {
        for (index, (x, y)) in points.iter().enumerate() {
            if index == 0 {
                self.move_to(*x, *y);
            } else {
                self.line_to(*x, *y);
            }
        }
        self.close();
    }

    /// An elliptical arc from the current point; angles are clockwise degrees.
    fn arc(&mut self, rx: f64, ry: f64, start: f64, sweep: f64) {
        let sweep = sweep.clamp(-360.0, 360.0);
        let steps = (sweep.abs() / 90.0).ceil().max(1.0) as usize;
        let step = sweep / steps as f64 * PI / 180.0;
        let mut angle = start * PI / 180.0;
        let center = (
            self.current.0 - rx * angle.cos(),
            self.current.1 - ry * angle.sin(),
        );
        let handle = 4.0 / 3.0 * (step / 4.0).tan();
        for _ in 0..steps {
            let end = angle + step;
            let point = |angle: f64| (center.0 + rx * angle.cos(), center.1 + ry * angle.sin());
            let (from, to) = (point(angle), point(end));
            self.push(
                'C',
                &[
                    (
                        from.0 - handle * rx * angle.sin(),
                        from.1 + handle * ry * angle.cos(),
                    ),
                    (
                        to.0 + handle * rx * end.sin(),
                        to.1 - handle * ry * end.cos(),
                    ),
                    to,
                ],
            );
            angle = end;
        }
    }

    fn finish(self, open: bool) -> Outline {
        Outline::Path {
            data: self.data,
            open,
        }
    }
}

pub(super) fn round(value: f64) -> f64 {
    let rounded = (value * 100.0).round() / 100.0;
    if rounded == 0.0 {
        0.0
    } else {
        rounded
    }
}

/// The outline described by `properties` (an `spPr`), if it describes one.
pub(super) fn outline(properties: XmlNode<'_>, width: f64, height: f64) -> Option<Outline> {
    if let Some(preset) = properties.child("prstGeom") {
        let name = preset.attr("prst")?;
        let adjustments = preset
            .child("avLst")
            .into_iter()
            .flat_map(XmlNode::children)
            .filter_map(|guide| {
                let value = guide
                    .attr("fmla")?
                    .strip_prefix("val ")?
                    .trim()
                    .parse()
                    .ok()?;
                Some((guide.attr("name")?.into_owned(), value))
            })
            .take(16)
            .collect::<BTreeMap<String, f64>>();
        return Some(preset_outline(&name, width, height, &adjustments));
    }
    custom_outline(properties.child("custGeom")?, width, height)
}

fn preset_outline(name: &str, w: f64, h: f64, adjustments: &BTreeMap<String, f64>) -> Outline {
    // An adjustment as a fraction, by its number: 0 is the plain `adj`.
    let adjust = |number: usize, default: f64| {
        let key = if number == 0 {
            "adj".to_string()
        } else {
            format!("adj{number}")
        };
        let raw = adjustments.get(&key).or(match number {
            0 => adjustments.get("adj1"),
            1 => adjustments.get("adj"),
            _ => None,
        });
        raw.copied().unwrap_or(default) / 100_000.0
    };
    let side = w.min(h);
    let polygon = |points: &[(f64, f64)]| {
        let mut path = PathBuilder::new(false);
        path.polygon(points);
        path.finish(false)
    };
    match name {
        "roundRect" | "flowChartAlternateProcess" => {
            Outline::Rounded(side * adjust(0, 16_667.0).clamp(0.0, 0.5))
        }
        "flowChartTerminator" => Outline::Rounded(side / 2.0),
        "round2SameRect" | "round1Rect" | "round2DiagRect" => {
            let first = side * adjust(1, 16_667.0).clamp(0.0, 0.5);
            let second = side * adjust(2, 0.0).clamp(0.0, 0.5);
            let [tl, tr, br, bl] = match name {
                "round1Rect" => [0.0, first, 0.0, 0.0],
                "round2DiagRect" => [first, second, first, second],
                _ => [first, first, second, second],
            };
            let mut path = PathBuilder::new(false);
            path.move_to(tl, 0.0);
            path.line_to(w - tr, 0.0);
            path.arc(tr, tr, 270.0, 90.0);
            path.line_to(w, h - br);
            path.arc(br, br, 0.0, 90.0);
            path.line_to(bl, h);
            path.arc(bl, bl, 90.0, 90.0);
            path.line_to(0.0, tl);
            path.arc(tl, tl, 180.0, 90.0);
            path.close();
            path.finish(false)
        }
        "snip1Rect" | "snip2SameRect" | "snip2DiagRect" | "foldedCorner" => {
            let cut = side * adjust(1, 16_667.0).clamp(0.0, 0.5);
            match name {
                "snip2SameRect" => polygon(&[
                    (cut, 0.0),
                    (w - cut, 0.0),
                    (w, cut),
                    (w, h),
                    (0.0, h),
                    (0.0, cut),
                ]),
                "snip2DiagRect" => polygon(&[
                    (0.0, 0.0),
                    (w - cut, 0.0),
                    (w, cut),
                    (w, h),
                    (cut, h),
                    (0.0, h - cut),
                ]),
                "foldedCorner" => {
                    polygon(&[(0.0, 0.0), (w, 0.0), (w, h - cut), (w - cut, h), (0.0, h)])
                }
                _ => polygon(&[(0.0, 0.0), (w - cut, 0.0), (w, cut), (w, h), (0.0, h)]),
            }
        }
        "ellipse" | "flowChartConnector" | "smileyFace" | "sun" => Outline::Ellipse,
        "line" | "straightConnector1" | "lineInv" => Outline::Line,
        "bentConnector2" => {
            let mut path = PathBuilder::new(false);
            path.move_to(0.0, 0.0);
            path.line_to(w, 0.0);
            path.line_to(w, h);
            path.finish(true)
        }
        "bentConnector3" | "bentConnector4" | "bentConnector5" => {
            let middle = w * adjust(1, 50_000.0);
            let mut path = PathBuilder::new(false);
            path.move_to(0.0, 0.0);
            path.line_to(middle, 0.0);
            path.line_to(middle, h);
            path.line_to(w, h);
            path.finish(true)
        }
        "curvedConnector2" | "curvedConnector3" | "curvedConnector4" | "curvedConnector5" => {
            let mut path = PathBuilder::new(false);
            path.move_to(0.0, 0.0);
            path.push('C', &[(w * 0.5, 0.0), (w * 0.5, h), (w, h)]);
            path.finish(true)
        }
        "triangle" | "isosTriangle" | "flowChartExtract" => polygon(&[
            (w * adjust(0, 50_000.0).clamp(0.0, 1.0), 0.0),
            (w, h),
            (0.0, h),
        ]),
        "flowChartMerge" => polygon(&[(0.0, 0.0), (w, 0.0), (w / 2.0, h)]),
        "rtTriangle" => polygon(&[(0.0, 0.0), (w, h), (0.0, h)]),
        "diamond" | "flowChartDecision" => {
            polygon(&[(w / 2.0, 0.0), (w, h / 2.0), (w / 2.0, h), (0.0, h / 2.0)])
        }
        "parallelogram" | "flowChartInputOutput" => {
            let slant = if name == "parallelogram" {
                (side * adjust(0, 25_000.0)).clamp(0.0, w)
            } else {
                w / 5.0
            };
            polygon(&[(slant, 0.0), (w, 0.0), (w - slant, h), (0.0, h)])
        }
        "trapezoid" => {
            let slant = (side * adjust(0, 25_000.0)).clamp(0.0, w / 2.0);
            polygon(&[(slant, 0.0), (w - slant, 0.0), (w, h), (0.0, h)])
        }
        "flowChartManualOperation" => polygon(&[(0.0, 0.0), (w, 0.0), (w * 0.8, h), (w * 0.2, h)]),
        "pentagon" => regular_polygon(5, w, h, -90.0),
        "heptagon" => regular_polygon(7, w, h, -90.0),
        "decagon" => regular_polygon(10, w, h, 0.0),
        "dodecagon" => regular_polygon(12, w, h, 15.0),
        "hexagon" | "flowChartPreparation" => {
            let inset = (side * adjust(0, 25_000.0)).clamp(0.0, w / 2.0);
            polygon(&[
                (inset, 0.0),
                (w - inset, 0.0),
                (w, h / 2.0),
                (w - inset, h),
                (inset, h),
                (0.0, h / 2.0),
            ])
        }
        "octagon" => {
            let cut = side * adjust(0, 29_289.0).clamp(0.0, 0.5);
            polygon(&[
                (cut, 0.0),
                (w - cut, 0.0),
                (w, cut),
                (w, h - cut),
                (w - cut, h),
                (cut, h),
                (0.0, h - cut),
                (0.0, cut),
            ])
        }
        "homePlate" | "flowChartOffpageConnector" => {
            let point = (side * adjust(0, 50_000.0)).clamp(0.0, w);
            polygon(&[
                (0.0, 0.0),
                (w - point, 0.0),
                (w, h / 2.0),
                (w - point, h),
                (0.0, h),
            ])
        }
        "chevron" => {
            let point = (side * adjust(0, 50_000.0)).clamp(0.0, w);
            polygon(&[
                (0.0, 0.0),
                (w - point, 0.0),
                (w, h / 2.0),
                (w - point, h),
                (0.0, h),
                (point, h / 2.0),
            ])
        }
        "rightArrow" | "leftArrow" | "notchedRightArrow" | "stripedRightArrow" => {
            let shaft = h * (1.0 - adjust(1, 50_000.0).clamp(0.0, 1.0)) / 2.0;
            let head = (side * adjust(2, 50_000.0)).clamp(0.0, w);
            let mirror = |x: f64| if name == "leftArrow" { w - x } else { x };
            polygon(&[
                (mirror(0.0), shaft),
                (mirror(w - head), shaft),
                (mirror(w - head), 0.0),
                (mirror(w), h / 2.0),
                (mirror(w - head), h),
                (mirror(w - head), h - shaft),
                (mirror(0.0), h - shaft),
            ])
        }
        "upArrow" | "downArrow" => {
            let shaft = w * (1.0 - adjust(1, 50_000.0).clamp(0.0, 1.0)) / 2.0;
            let head = (side * adjust(2, 50_000.0)).clamp(0.0, h);
            let mirror = |y: f64| if name == "upArrow" { h - y } else { y };
            polygon(&[
                (shaft, mirror(0.0)),
                (shaft, mirror(h - head)),
                (0.0, mirror(h - head)),
                (w / 2.0, mirror(h)),
                (w, mirror(h - head)),
                (w - shaft, mirror(h - head)),
                (w - shaft, mirror(0.0)),
            ])
        }
        "leftRightArrow" => {
            let shaft = h * (1.0 - adjust(1, 50_000.0).clamp(0.0, 1.0)) / 2.0;
            let head = (side * adjust(2, 50_000.0)).clamp(0.0, w / 2.0);
            polygon(&[
                (0.0, h / 2.0),
                (head, 0.0),
                (head, shaft),
                (w - head, shaft),
                (w - head, 0.0),
                (w, h / 2.0),
                (w - head, h),
                (w - head, h - shaft),
                (head, h - shaft),
                (head, h),
            ])
        }
        "plus" | "mathPlus" => {
            let arm = if name == "plus" {
                side * adjust(0, 25_000.0).clamp(0.0, 0.5)
            } else {
                side * 0.38
            };
            polygon(&[
                (arm, 0.0),
                (w - arm, 0.0),
                (w - arm, arm),
                (w, arm),
                (w, h - arm),
                (w - arm, h - arm),
                (w - arm, h),
                (arm, h),
                (arm, h - arm),
                (0.0, h - arm),
                (0.0, arm),
                (arm, arm),
            ])
        }
        "star4" | "star5" | "star6" | "star7" | "star8" | "star10" | "star12" | "star16"
        | "star24" | "star32" => {
            let count = name[4..].parse::<usize>().unwrap_or(5);
            let default = match count {
                4 => 12_500.0,
                5 => 19_098.0,
                6 => 28_868.0,
                7 => 34_601.0,
                _ => 37_500.0,
            };
            let inner = adjust(0, default).clamp(0.0, 0.5) * 2.0;
            let points = (0..count * 2)
                .map(|index| {
                    let angle = (index as f64 / count as f64) * PI - PI / 2.0;
                    let radius = if index % 2 == 0 { 1.0 } else { inner };
                    (
                        w / 2.0 * (1.0 + radius * angle.cos()),
                        h / 2.0 * (1.0 + radius * angle.sin()),
                    )
                })
                .collect::<Vec<_>>();
            polygon(&points)
        }
        "donut" | "noSmoking" | "frame" => {
            let ring =
                side * adjust(0, if name == "frame" { 12_500.0 } else { 25_000.0 }).clamp(0.0, 0.5);
            let mut path = PathBuilder::new(true);
            if name == "frame" {
                path.polygon(&[(0.0, 0.0), (w, 0.0), (w, h), (0.0, h)]);
                path.polygon(&[
                    (ring, ring),
                    (w - ring, ring),
                    (w - ring, h - ring),
                    (ring, h - ring),
                ]);
            } else {
                path.move_to(w, h / 2.0);
                path.arc(w / 2.0, h / 2.0, 0.0, 360.0);
                path.close();
                path.move_to(w - ring, h / 2.0);
                path.arc(w / 2.0 - ring, h / 2.0 - ring, 0.0, 360.0);
                path.close();
            }
            path.finish(false)
        }
        "pie" | "chord" | "arc" => {
            let angle = |number: usize, default: f64| {
                adjustments
                    .get(&format!("adj{number}"))
                    .copied()
                    .unwrap_or(default)
                    / 60_000.0
            };
            let (start, end) = match name {
                "arc" => (angle(1, 16_200_000.0), angle(2, 0.0)),
                "chord" => (angle(1, 2_700_000.0), angle(2, 16_200_000.0)),
                _ => (angle(1, 0.0), angle(2, 16_200_000.0)),
            };
            let sweep = (end - start).rem_euclid(360.0);
            let radians = start * PI / 180.0;
            let mut path = PathBuilder::new(false);
            path.move_to(
                w / 2.0 * (1.0 + radians.cos()),
                h / 2.0 * (1.0 + radians.sin()),
            );
            path.arc(w / 2.0, h / 2.0, start, sweep);
            if name == "pie" {
                path.line_to(w / 2.0, h / 2.0);
            }
            if name != "arc" {
                path.close();
            }
            path.finish(name == "arc")
        }
        "blockArc" => {
            let start = adjustments.get("adj1").copied().unwrap_or(10_800_000.0) / 60_000.0;
            let end = adjustments.get("adj2").copied().unwrap_or(0.0) / 60_000.0;
            let ring = side * adjust(3, 25_000.0).clamp(0.0, 0.5);
            let sweep = (end - start).rem_euclid(360.0);
            let (rx, ry) = (w / 2.0, h / 2.0);
            let at = |degrees: f64, rx: f64, ry: f64| {
                let radians = degrees * PI / 180.0;
                (w / 2.0 + rx * radians.cos(), h / 2.0 + ry * radians.sin())
            };
            let mut path = PathBuilder::new(false);
            let from = at(start, rx, ry);
            path.move_to(from.0, from.1);
            path.arc(rx, ry, start, sweep);
            let inner = at(start + sweep, rx - ring, ry - ring);
            path.line_to(inner.0, inner.1);
            path.arc(rx - ring, ry - ring, start + sweep, -sweep);
            path.close();
            path.finish(false)
        }
        "can" | "flowChartMagneticDisk" => {
            let cap = (side * adjust(0, 25_000.0) / 2.0).clamp(0.0, h / 2.0);
            let mut path = PathBuilder::new(false);
            path.move_to(0.0, cap);
            path.arc(w / 2.0, cap, 180.0, 180.0);
            path.line_to(w, h - cap);
            path.arc(w / 2.0, cap, 0.0, 180.0);
            path.close();
            path.finish(false)
        }
        "wedgeRectCallout" | "wedgeRoundRectCallout" | "wedgeEllipseCallout" => {
            let tip = (
                w * (0.5 + adjust(1, -20_833.0)),
                h * (0.5 + adjust(2, 62_500.0)),
            );
            callout(w, h, tip)
        }
        "leftBrace" | "rightBrace" | "leftBracket" | "rightBracket" => {
            let mirror = |x: f64| if name.starts_with("right") { w - x } else { x };
            let mut path = PathBuilder::new(false);
            path.move_to(mirror(w), 0.0);
            if name.ends_with("Brace") {
                let bend = (side * adjust(1, 8_333.0)).clamp(0.0, h / 4.0);
                let middle = h * adjust(2, 50_000.0).clamp(0.0, 1.0);
                path.push(
                    'C',
                    &[
                        (mirror(w / 2.0), 0.0),
                        (mirror(w / 2.0), 0.0),
                        (mirror(w / 2.0), bend),
                    ],
                );
                path.line_to(mirror(w / 2.0), middle - bend);
                path.push(
                    'C',
                    &[
                        (mirror(w / 2.0), middle),
                        (mirror(w / 2.0), middle),
                        (mirror(0.0), middle),
                    ],
                );
                path.push(
                    'C',
                    &[
                        (mirror(w / 2.0), middle),
                        (mirror(w / 2.0), middle),
                        (mirror(w / 2.0), middle + bend),
                    ],
                );
                path.line_to(mirror(w / 2.0), h - bend);
                path.push(
                    'C',
                    &[(mirror(w / 2.0), h), (mirror(w / 2.0), h), (mirror(w), h)],
                );
            } else {
                let bend = (side * adjust(0, 8_333.0)).clamp(0.0, h / 2.0);
                path.push(
                    'C',
                    &[(mirror(0.0), 0.0), (mirror(0.0), 0.0), (mirror(0.0), bend)],
                );
                path.line_to(mirror(0.0), h - bend);
                path.push('C', &[(mirror(0.0), h), (mirror(0.0), h), (mirror(w), h)]);
            }
            path.finish(true)
        }
        "cloud" | "cloudCallout" => {
            let mut path = PathBuilder::new(false);
            const BUMPS: usize = 9;
            let at = |index: usize| {
                let angle = index as f64 / BUMPS as f64 * 2.0 * PI;
                (
                    w / 2.0 + w * 0.40 * angle.cos(),
                    h / 2.0 + h * 0.36 * angle.sin(),
                )
            };
            path.move_to(at(0).0, at(0).1);
            for index in 0..BUMPS {
                let (from, to) = (at(index), at(index + 1));
                let middle = ((index as f64 + 0.5) / BUMPS as f64) * 2.0 * PI;
                let bulge = (w * 0.17 * middle.cos(), h * 0.19 * middle.sin());
                path.push(
                    'C',
                    &[
                        (from.0 + bulge.0, from.1 + bulge.1),
                        (to.0 + bulge.0, to.1 + bulge.1),
                        to,
                    ],
                );
            }
            path.close();
            path.finish(false)
        }
        "heart" => {
            let mut path = PathBuilder::new(false);
            path.move_to(w / 2.0, h / 4.0);
            path.push(
                'C',
                &[(w * 0.71, -h / 3.0), (w * 1.52, h / 4.0), (w / 2.0, h)],
            );
            path.push(
                'C',
                &[
                    (-w * 0.52, h / 4.0),
                    (w * 0.29, -h / 3.0),
                    (w / 2.0, h / 4.0),
                ],
            );
            path.close();
            path.finish(false)
        }
        "teardrop" => {
            let mut path = PathBuilder::new(false);
            path.move_to(0.0, h / 2.0);
            path.arc(w / 2.0, h / 2.0, 180.0, 90.0);
            path.line_to(w, 0.0);
            path.line_to(w, h / 2.0);
            path.arc(w / 2.0, h / 2.0, 0.0, 180.0);
            path.close();
            path.finish(false)
        }
        "wave" | "flowChartDocument" | "flowChartPunchedTape" => {
            let mut path = PathBuilder::new(false);
            let dip = h * 0.12;
            path.move_to(
                0.0,
                if name == "flowChartDocument" {
                    0.0
                } else {
                    dip
                },
            );
            if name == "flowChartDocument" {
                path.line_to(w, 0.0);
            } else {
                path.push(
                    'C',
                    &[(w / 3.0, -dip), (w * 2.0 / 3.0, dip * 3.0), (w, dip)],
                );
            }
            path.line_to(w, h - dip);
            path.push(
                'C',
                &[
                    (w * 2.0 / 3.0, h - dip * 3.0),
                    (w / 3.0, h + dip),
                    (0.0, h - dip),
                ],
            );
            path.close();
            path.finish(false)
        }
        "mathMinus" => polygon(&[
            (w * 0.13, h * 0.38),
            (w * 0.87, h * 0.38),
            (w * 0.87, h * 0.62),
            (w * 0.13, h * 0.62),
        ]),
        "lightningBolt" => polygon(&[
            (w * 0.39, 0.0),
            (w * 0.60, h * 0.28),
            (w * 0.51, h * 0.32),
            (w * 0.77, h * 0.55),
            (w * 0.67, h * 0.60),
            (w, h),
            (w * 0.46, h * 0.69),
            (w * 0.57, h * 0.64),
            (w * 0.23, h * 0.45),
            (w * 0.35, h * 0.39),
            (0.0, h * 0.18),
        ]),
        _ => Outline::Rectangle,
    }
}

fn regular_polygon(count: usize, w: f64, h: f64, start: f64) -> Outline {
    let points = (0..count)
        .map(|index| {
            let angle = (start + index as f64 * 360.0 / count as f64) * PI / 180.0;
            (angle.cos(), angle.sin())
        })
        .collect::<Vec<_>>();
    let bounds = |pick: fn(&(f64, f64)) -> f64| {
        let values = points.iter().map(pick);
        (
            values.clone().fold(f64::INFINITY, f64::min),
            values.fold(f64::NEG_INFINITY, f64::max),
        )
    };
    let (left, right) = bounds(|point| point.0);
    let (top, bottom) = bounds(|point| point.1);
    let mut path = PathBuilder::new(false);
    path.polygon(
        &points
            .iter()
            .map(|(x, y)| {
                (
                    (x - left) / (right - left) * w,
                    (y - top) / (bottom - top) * h,
                )
            })
            .collect::<Vec<_>>(),
    );
    path.finish(false)
}

/// A rectangle with a pointer from its nearest edge to `tip`.
fn callout(w: f64, h: f64, tip: (f64, f64)) -> Outline {
    let mut path = PathBuilder::new(false);
    let (dx, dy) = (
        (tip.0 - w / 2.0) / w.max(1.0),
        (tip.1 - h / 2.0) / h.max(1.0),
    );
    let base = |edge: f64, offset: f64| {
        let start = if offset < 0.0 { 0.17 } else { 0.58 };
        (edge * start, edge * (start + 0.25))
    };
    let vertical = dy.abs() >= dx.abs();
    let (x0, x1) = base(w, dx);
    let (y0, y1) = base(h, dy);
    let mut points = vec![(0.0, 0.0)];
    if vertical && dy < 0.0 {
        points.extend([(x0, 0.0), tip, (x1, 0.0)]);
    }
    points.push((w, 0.0));
    if !vertical && dx >= 0.0 {
        points.extend([(w, y0), tip, (w, y1)]);
    }
    points.push((w, h));
    if vertical && dy >= 0.0 {
        points.extend([(x1, h), tip, (x0, h)]);
    }
    points.push((0.0, h));
    if !vertical && dx < 0.0 {
        points.extend([(0.0, y1), tip, (0.0, y0)]);
    }
    path.polygon(&points);
    path.finish(false)
}

/// Named values of a custom shape: its size plus the guides it defines.
struct Guides(BTreeMap<String, f64>);

impl Guides {
    fn new(node: XmlNode<'_>, width: f64, height: f64) -> Self {
        let side = width.min(height);
        let mut guides = Self(
            [
                ("w", width),
                ("h", height),
                ("l", 0.0),
                ("t", 0.0),
                ("r", width),
                ("b", height),
                ("hc", width / 2.0),
                ("vc", height / 2.0),
                ("wd2", width / 2.0),
                ("hd2", height / 2.0),
                ("wd4", width / 4.0),
                ("hd4", height / 4.0),
                ("ss", side),
                ("ls", width.max(height)),
                ("ssd2", side / 2.0),
                ("cd8", 2_700_000.0),
                ("cd4", 5_400_000.0),
                ("cd2", 10_800_000.0),
                ("3cd4", 16_200_000.0),
            ]
            .into_iter()
            .map(|(name, value)| (name.to_string(), value))
            .collect(),
        );
        let definitions = ["avLst", "gdLst"]
            .into_iter()
            .filter_map(|list| node.child(list))
            .flat_map(XmlNode::children)
            .take(MAX_GUIDES);
        for definition in definitions {
            let (Some(name), Some(formula)) = (definition.attr("name"), definition.attr("fmla"))
            else {
                continue;
            };
            let value = guides.evaluate(&formula);
            guides.0.insert(name.into_owned(), value);
        }
        guides
    }

    fn value(&self, token: &str) -> f64 {
        token
            .parse::<f64>()
            .ok()
            .or_else(|| self.0.get(token).copied())
            .filter(|value| value.is_finite())
            .unwrap_or(0.0)
    }

    fn evaluate(&self, formula: &str) -> f64 {
        let mut tokens = formula.split_ascii_whitespace();
        let operation = tokens.next().unwrap_or("");
        let mut next = || tokens.next().map_or(0.0, |token| self.value(token));
        let (x, y, z) = (next(), next(), next());
        let radians = |angle: f64| angle / 60_000.0 * PI / 180.0;
        let degrees = |angle: f64| angle * 180.0 / PI * 60_000.0;
        let divide = |a: f64, b: f64| if b == 0.0 { 0.0 } else { a / b };
        let value = match operation {
            "val" => x,
            "*/" => divide(x * y, z),
            "+-" => x + y - z,
            "+/" => divide(x + y, z),
            "?:" => {
                if x > 0.0 {
                    y
                } else {
                    z
                }
            }
            "abs" => x.abs(),
            "sqrt" => x.max(0.0).sqrt(),
            "max" => x.max(y),
            "min" => x.min(y),
            "pin" => y.max(x).min(z),
            "mod" => (x * x + y * y + z * z).sqrt(),
            "sin" => x * radians(y).sin(),
            "cos" => x * radians(y).cos(),
            "tan" => x * radians(y).tan(),
            "at2" => degrees(y.atan2(x)),
            "cat2" => x * z.atan2(y).cos(),
            "sat2" => x * z.atan2(y).sin(),
            _ => 0.0,
        };
        if value.is_finite() {
            value
        } else {
            0.0
        }
    }
}

fn custom_outline(node: XmlNode<'_>, width: f64, height: f64) -> Option<Outline> {
    let paths = node.child("pathLst")?;
    let single = paths.children().count() == 1;
    let mut builder = PathBuilder::new(single);
    let mut open = true;
    for path in paths.children().filter(|child| child.is("path")) {
        let path_width = path.number("w").filter(|value| *value > 0.0);
        let path_height = path.number("h").filter(|value| *value > 0.0);
        let emu = super::super::OFFICE_EMUS_PER_DIP;
        let guides = Guides::new(
            node,
            path_width.unwrap_or(width * emu),
            path_height.unwrap_or(height * emu),
        );
        let scale_x = path_width.map_or(1.0 / emu, |value| width / value);
        let scale_y = path_height.map_or(1.0 / emu, |value| height / value);
        for command in path.children() {
            let points = command
                .children()
                .filter(|child| child.is("pt"))
                .map(|point| {
                    let axis = |name| point.attr(name).map_or(0.0, |value| guides.value(&value));
                    (axis("x") * scale_x, axis("y") * scale_y)
                })
                .take(3)
                .collect::<Vec<_>>();
            match (command.name(), points.as_slice()) {
                ("moveTo", [point, ..]) => builder.push('M', &[*point]),
                ("lnTo", [point, ..]) => builder.push('L', &[*point]),
                ("cubicBezTo", [first, second, end]) => {
                    builder.push('C', &[*first, *second, *end]);
                }
                ("quadBezTo", [control, end, ..]) => {
                    let from = builder.current;
                    let blend = |point: (f64, f64)| {
                        (
                            point.0 + (control.0 - point.0) * 2.0 / 3.0,
                            point.1 + (control.1 - point.1) * 2.0 / 3.0,
                        )
                    };
                    builder.push('C', &[blend(from), blend(*end), *end]);
                }
                ("arcTo", _) => {
                    let value = |name| command.attr(name).map_or(0.0, |value| guides.value(&value));
                    builder.arc(
                        value("wR") * scale_x,
                        value("hR") * scale_y,
                        value("stAng") / 60_000.0,
                        value("swAng") / 60_000.0,
                    );
                }
                ("close", _) => {
                    builder.close();
                    open = false;
                }
                _ => {}
            }
        }
    }
    (builder.commands > 1).then(|| builder.finish(open))
}

/// How far text stays inside the outline, as fractions of its width and height.
pub(super) fn text_inset(properties: XmlNode<'_>) -> [f64; 4] {
    let preset = properties
        .child("prstGeom")
        .and_then(|preset| preset.attr("prst"));
    match preset.as_deref() {
        Some("ellipse" | "flowChartConnector" | "teardrop" | "cloud") => {
            [0.146, 0.146, 0.146, 0.146]
        }
        Some("diamond" | "flowChartDecision") => [0.25, 0.25, 0.25, 0.25],
        Some("triangle") => [0.25, 0.5, 0.25, 0.0],
        Some("rtTriangle") => [0.08, 0.5, 0.42, 0.08],
        Some("hexagon" | "octagon") => [0.1, 0.1, 0.1, 0.1],
        Some("chevron") => [0.12, 0.0, 0.12, 0.0],
        _ => [0.0; 4],
    }
}
