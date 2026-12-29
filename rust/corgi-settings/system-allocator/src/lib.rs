//! Стоит на месте tikv-jemallocator в замере: в песочнице Corgi на Ubuntu jemalloc не собирается. Память выдаёт система.

use std::alloc::{GlobalAlloc, Layout, System};

pub struct Jemalloc;

// SAFETY: все вызовы переданы системному распределителю без изменений.
unsafe impl GlobalAlloc for Jemalloc {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        System.alloc(layout)
    }

    unsafe fn dealloc(&self, pointer: *mut u8, layout: Layout) {
        System.dealloc(pointer, layout)
    }
}
