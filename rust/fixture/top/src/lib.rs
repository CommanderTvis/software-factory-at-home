#[cfg(test)]
mod tests {
    #[test]
    fn report() {
        assert!(super::text().starts_with("Report"));
        assert_eq!(base::plain(1), 2);
    }
}

pub fn text() -> String {
    base::PAIR[0] = 3;
    let square = base::shapes::Square::new(2);
    format!("{} {} {}", middle::report(), macros::seven(), square.secret())
}
