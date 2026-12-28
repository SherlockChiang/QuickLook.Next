//! Brings characters from fonts into the form people type, so that a search finds them and copied
//! text can be used elsewhere.

/// U+2F00 to U+2FD5. Programs that print to PDF often report these instead of the common
/// characters, which look exactly the same.
const KANGXI_RADICALS: &str = "一丨丶丿乙亅二亠人儿入八冂冖冫几凵刀力勹匕匚匸十卜卩厂厶又口囗土士夂夊夕大女子宀寸小尢尸屮山巛工己巾干幺广廴廾弋弓彐彡彳心戈戶手支攴文斗斤方无日曰月木欠止歹殳毋比毛氏气水火爪父爻爿片牙牛犬玄玉瓜瓦甘生用田疋疒癶白皮皿目矛矢石示禸禾穴立竹米糸缶网羊羽老而耒耳聿肉臣自至臼舌舛舟艮色艸虍虫血行衣襾見角言谷豆豕豸貝赤走足身車辛辰辵邑酉釆里金長門阜隶隹雨靑非面革韋韭音頁風飛食首香馬骨高髟鬥鬯鬲鬼魚鳥鹵鹿麥麻黃黍黑黹黽鼎鼓鼠鼻齊齒龍龜龠";

pub(super) fn push(text: &mut String, character: char) {
    match character {
        '\u{FB00}' => text.push_str("ff"),
        '\u{FB01}' => text.push_str("fi"),
        '\u{FB02}' => text.push_str("fl"),
        '\u{FB03}' => text.push_str("ffi"),
        '\u{FB04}' => text.push_str("ffl"),
        '\u{FB05}' | '\u{FB06}' => text.push_str("st"),
        // A hyphen that is on the page is there to be read.
        '\u{AD}' => text.push('-'),
        '\u{A0}' | '\u{2000}'..='\u{200A}' | '\u{202F}' | '\t' | '\n' | '\r' => text.push(' '),
        // The bullets of the Symbol and Wingdings fonts.
        '\u{F0B7}' => text.push('•'),
        '\u{F0A7}' => text.push('▪'),
        '\u{2F00}'..='\u{2FD5}' => {
            // Each of them takes three bytes.
            let at = (character as usize - 0x2F00) * 3;
            text.push_str(&KANGXI_RADICALS[at..at + 3]);
        }
        '\u{2E80}'..='\u{2EF3}' => text.push(simplified_radical(character)),
        '\u{200B}' | '\u{FEFF}' | '\u{FFFD}' => {}
        _ if character.is_control() => {}
        _ => text.push(character),
    }
}

fn simplified_radical(character: char) -> char {
    match character {
        '⺟' => '母',
        '⺠' => '民',
        '⻄' => '西',
        '⻅' => '见',
        '⻆' => '角',
        '⻉' => '贝',
        '⻋' => '车',
        '⻓' => '长',
        '⻔' => '门',
        '⻘' => '青',
        '⻙' => '韦',
        '⻚' => '页',
        '⻛' => '风',
        '⻜' => '飞',
        '⻝' => '食',
        '⻢' => '马',
        '⻣' => '骨',
        '⻤' => '鬼',
        '⻥' => '鱼',
        '⻦' => '鸟',
        '⻧' => '卤',
        '⻨' => '麦',
        '⻩' => '黄',
        '⻬' => '齐',
        '⻮' => '齿',
        '⻰' => '龙',
        '⻳' => '龟',
        other => other,
    }
}

/// Whether text goes on without spaces between words.
pub(super) fn is_ideographic(character: char) -> bool {
    matches!(character,
        '\u{2E80}'..='\u{9FFF}' | '\u{F900}'..='\u{FAFF}' | '\u{FE30}'..='\u{FE4F}'
        | '\u{FF00}'..='\u{FFEF}' | '\u{20000}'..='\u{3FFFF}')
}

#[cfg(test)]
mod tests {
    use super::{push, KANGXI_RADICALS};

    fn plain(text: &str) -> String {
        let mut plain = String::new();
        text.chars().for_each(|c| push(&mut plain, c));
        plain
    }

    #[test]
    fn look_alikes_become_the_common_characters() {
        assert_eq!(KANGXI_RADICALS.len(), 214 * 3);
        assert_eq!(plain("\u{2F00}\u{2F42}\u{2FD5}⻚⻳"), "一文龠页龟");
        assert_eq!(plain("e\u{FB03}cient\u{A0}co\u{AD}op"), "efficient co-op");
        assert_eq!(plain("\u{F0B7}a\u{0}\u{200B}b\u{FFFD}中"), "•ab中");
    }
}
