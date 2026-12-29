pub trait Shape {
    fn area(&self) -> u32;

    fn describe(&self) -> String {
        format!("area {}", self.area())
    }
}

#[derive(Debug, Clone)]
pub struct Square {
    pub side: u32,
    hidden: Hidden,
}

#[derive(Debug, Clone)]
struct Hidden(u8);

impl Square {
    pub fn new(side: u32) -> Self {
        Square { side, hidden: Hidden(1) }
    }

    pub fn secret(&self) -> u8 {
        self.hidden.0
    }
}

impl Shape for Square {
    fn area(&self) -> u32 {
        self.side * self.side
    }
}
