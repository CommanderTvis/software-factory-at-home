//! Очередь демона: кому из worktree достанется следующее место.
//! Проверки (`check`) идут раньше фоновых сборок, а внутри класса места делятся поровну между worktree.

use std::collections::{HashMap, HashSet};
use std::sync::{Condvar, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

/// Проверка держит место всё время обхода решения, а процессор занимает только внутри воркера, который сам
/// раздаёт работу по свободным ядрам. Поэтому мест для проверок больше, чем для сборок.
const CHECKS_PER_SLOT: usize = 4;

/// Сколько worktree помнит очередь, чтобы делить места по справедливости.
const REMEMBERED: usize = 1024;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    /// Агент ждёт ответа прямо сейчас.
    Check,
    /// Компиляция из сборки или сравнение со стоковым компилятором.
    Background,
}

/// Делит ядра между воркерами. У каждого указано, сколько ядер он занимает, или None, если занял бы и больше.
/// Сытый получает своё и одно ядро про запас, остальное поровну у голодных. Меньше одного ядра не бывает ни у кого.
pub fn shares(cores: usize, demands: &[Option<f64>]) -> Vec<usize> {
    let mut left = cores;
    let mut result = vec![0; demands.len()];
    let mut order: Vec<_> = (0..demands.len()).collect();
    #[allow(clippy::cast_possible_truncation, clippy::cast_sign_loss)]
    let want = |index: usize| demands[index].map_or(usize::MAX, |busy| busy.ceil() as usize + 1);
    order.sort_by_key(|index| want(*index));
    for (place, index) in order.iter().enumerate() {
        let fair = left.div_ceil(demands.len() - place);
        result[*index] = want(*index).min(fair).max(1);
        left = left.saturating_sub(result[*index]);
    }
    // Голодных нет: свободные ядра пригодятся тому, у кого работа прибавится до следующего замера.
    if let Some(last) = order.last() {
        result[*last] += left;
    }
    result
}

struct Waiting {
    ticket: u64,
    root: String,
    kind: Kind,
}

struct State {
    slots: usize,
    next: u64,
    waiting: Vec<Waiting>,
    granted: HashSet<u64>,
    checks: usize,
    background: usize,
    /// Занятые места каждого worktree.
    running: HashMap<String, usize>,
    /// Когда worktree последний раз получил место, по счётчику выдач.
    served: HashMap<String, u64>,
    grants: u64,
    over_budget: bool,
    progress: Instant,
}

impl State {
    fn new(slots: usize) -> Self {
        Self {
            slots: slots.max(1),
            next: 0,
            waiting: Vec::new(),
            granted: HashSet::new(),
            checks: 0,
            background: 0,
            running: HashMap::new(),
            served: HashMap::new(),
            grants: 0,
            over_budget: false,
            progress: Instant::now(),
        }
    }

    /// Место в очереди, чей запрос начинается следующим, или None, если пока никто начаться не может.
    fn pick(&self) -> Option<usize> {
        // Последний запрос не ждёт никого: иначе при слишком малом бюджете работа встала бы насовсем.
        if self.over_budget && self.checks + self.background > 0 {
            return None;
        }
        let best = |kind: Kind| {
            self.waiting
                .iter()
                .enumerate()
                .filter(|(_, waiting)| waiting.kind == kind)
                .min_by_key(|(_, waiting)| {
                    (
                        self.running.get(&waiting.root).copied().unwrap_or(0),
                        self.served.get(&waiting.root).copied().unwrap_or(0),
                        waiting.ticket,
                    )
                })
                .map(|(index, _)| index)
        };
        if self.checks < self.slots * CHECKS_PER_SLOT
            && let Some(index) = best(Kind::Check)
        {
            return Some(index);
        }
        // Пока идёт проверка, сборки уступают ей одно место в воркере.
        let limit = if self.checks > 0 {
            (self.slots - 1).max(1)
        } else {
            self.slots
        };
        (self.background < limit).then(|| best(Kind::Background))?
    }

    fn grant(&mut self) -> bool {
        let mut any = false;
        while let Some(index) = self.pick() {
            let waiting = self.waiting.remove(index);
            self.grants += 1;
            self.served.insert(waiting.root.clone(), self.grants);
            if self.served.len() > REMEMBERED
                && let Some(oldest) = self
                    .served
                    .iter()
                    .min_by_key(|(_, grant)| **grant)
                    .map(|(root, _)| root.clone())
            {
                self.served.remove(&oldest);
            }
            *self.running.entry(waiting.root).or_default() += 1;
            *self.counter(waiting.kind) += 1;
            self.granted.insert(waiting.ticket);
            any = true;
        }
        any
    }

    fn counter(&mut self, kind: Kind) -> &mut usize {
        match kind {
            Kind::Check => &mut self.checks,
            Kind::Background => &mut self.background,
        }
    }

    fn release(&mut self, ticket: u64, root: &str, kind: Kind) {
        if self.granted.remove(&ticket) {
            *self.counter(kind) -= 1;
            if let Some(count) = self.running.get_mut(root) {
                *count -= 1;
                if *count == 0 {
                    self.running.remove(root);
                }
            }
            self.progress = Instant::now();
        } else {
            self.waiting.retain(|waiting| waiting.ticket != ticket);
        }
    }
}

pub struct Queue {
    state: Mutex<State>,
    changed: Condvar,
}

/// Место в очереди. Освобождается само, когда запрос выполнен или отменён.
pub struct Ticket<'a> {
    queue: &'a Queue,
    number: u64,
    root: String,
    kind: Kind,
}

/// Занятость очереди: всего и по worktree.
#[derive(Default)]
pub struct Load {
    pub running: usize,
    pub queued: usize,
    pub queued_checks: usize,
    pub over_budget: bool,
    /// Корень worktree → (выполняется, ждёт).
    pub roots: HashMap<String, (usize, usize)>,
}

impl Queue {
    pub fn new(slots: usize) -> Self {
        Self {
            state: Mutex::new(State::new(slots)),
            changed: Condvar::new(),
        }
    }

    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn update<T>(&self, change: impl FnOnce(&mut State) -> T) -> T {
        let mut state = self.lock();
        let result = change(&mut state);
        if state.grant() {
            self.changed.notify_all();
        }
        result
    }

    pub fn enter(&self, root: &str, kind: Kind) -> Ticket<'_> {
        let number = self.update(|state| {
            state.next += 1;
            state.waiting.push(Waiting {
                ticket: state.next,
                root: root.to_owned(),
                kind,
            });
            state.next
        });
        Ticket {
            queue: self,
            number,
            root: root.to_owned(),
            kind,
        }
    }

    /// Пока память выше бюджета, новый запрос ждёт завершения начатых.
    pub fn set_over_budget(&self, over: bool) {
        self.update(|state| state.over_budget = over);
    }

    pub fn load(&self) -> Load {
        let state = self.lock();
        let mut roots: HashMap<String, (usize, usize)> = HashMap::new();
        for (root, count) in &state.running {
            roots.entry(root.clone()).or_default().0 = *count;
        }
        for waiting in &state.waiting {
            roots.entry(waiting.root.clone()).or_default().1 += 1;
        }
        Load {
            running: state.checks + state.background,
            queued: state.waiting.len(),
            queued_checks: state
                .waiting
                .iter()
                .filter(|waiting| waiting.kind == Kind::Check)
                .count(),
            over_budget: state.over_budget,
            roots,
        }
    }

    /// Сколько времени в очереди ничего не завершалось.
    pub fn stalled(&self) -> Duration {
        self.lock().progress.elapsed()
    }
}

impl Ticket<'_> {
    /// Ждёт своей очереди не дольше `timeout`. Возвращает true, когда место получено.
    pub fn wait(&self, timeout: Duration) -> bool {
        let state = self.queue.lock();
        let (state, _) = self
            .queue
            .changed
            .wait_timeout_while(state, timeout, |state| {
                !state.granted.contains(&self.number)
            })
            .unwrap_or_else(PoisonError::into_inner);
        state.granted.contains(&self.number)
    }
}

impl Drop for Ticket<'_> {
    fn drop(&mut self) {
        self.queue
            .update(|state| state.release(self.number, &self.root, self.kind));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn granted(ticket: &Ticket) -> bool {
        ticket.wait(Duration::ZERO)
    }

    #[test]
    fn hungry_worker_gets_the_cores_another_does_not_use() {
        assert_eq!(shares(12, &[None]), [12]);
        assert_eq!(shares(12, &[None, None]), [6, 6]);
        assert_eq!(shares(12, &[Some(1.2), None]), [3, 9]);
        assert_eq!(shares(12, &[None, Some(20.0)]), [6, 6]);
        assert_eq!(shares(12, &[Some(1.0), Some(2.0)]), [2, 10]);
        assert_eq!(shares(1, &[None, None]), [1, 1]);
        assert!(shares(8, &[]).is_empty());
    }

    #[test]
    fn big_build_does_not_starve_another_worktree() {
        let queue = Queue::new(1);
        let mut big: Vec<_> = (0..20)
            .map(|_| queue.enter("big", Kind::Background))
            .collect();
        let small = queue.enter("small", Kind::Background);
        assert!(granted(&big[0]) && !granted(&small));
        big.remove(0);
        assert!(granted(&small) && !granted(&big[0]));
    }

    #[test]
    fn worktrees_take_turns_even_when_one_comes_back_each_time() {
        let queue = Queue::new(1);
        let mut order = Vec::new();
        let mut waiting = vec![
            ("a", queue.enter("a", Kind::Background)),
            ("b", queue.enter("b", Kind::Background)),
        ];
        for _ in 0..6 {
            let index = waiting.iter().position(|(_, t)| granted(t)).unwrap();
            let (root, ticket) = waiting.remove(index);
            order.push(root);
            // Следующий запрос приходит до того, как освободилось место, как у сборки с несколькими узлами.
            waiting.push((root, queue.enter(root, Kind::Background)));
            drop(ticket);
        }
        assert_eq!(order, ["a", "b", "a", "b", "a", "b"]);
    }

    #[test]
    fn check_goes_before_queued_builds_and_takes_a_slot_from_them() {
        let queue = Queue::new(2);
        let first = queue.enter("big", Kind::Background);
        let second = queue.enter("big", Kind::Background);
        let third = queue.enter("big", Kind::Background);
        assert!(granted(&first) && granted(&second) && !granted(&third));
        let check = queue.enter("small", Kind::Check);
        assert!(granted(&check));
        drop(first);
        assert!(!granted(&third), "сборка должна уступить место проверке");
        drop(check);
        assert!(granted(&third));
    }

    #[test]
    fn checks_never_stop_builds_completely() {
        let queue = Queue::new(1);
        let _check = queue.enter("a", Kind::Check);
        assert!(granted(&queue.enter("b", Kind::Background)));
    }

    #[test]
    fn cancelled_requests_free_their_slots() {
        let queue = Queue::new(1);
        let running = queue.enter("a", Kind::Background);
        let cancelled = queue.enter("b", Kind::Background);
        let next = queue.enter("c", Kind::Background);
        drop(cancelled);
        assert!(!granted(&next));
        drop(running);
        assert!(granted(&next));
        drop(next);
        let load = queue.load();
        assert_eq!((load.running, load.queued, load.roots.len()), (0, 0, 0));
    }

    #[test]
    fn over_budget_requests_run_one_at_a_time() {
        let queue = Queue::new(4);
        queue.set_over_budget(true);
        let first = queue.enter("a", Kind::Check);
        let second = queue.enter("b", Kind::Check);
        assert!(granted(&first) && !granted(&second));
        drop(first);
        assert!(granted(&second));
        let third = queue.enter("c", Kind::Check);
        assert!(!granted(&third));
        queue.set_over_budget(false);
        assert!(granted(&third));
    }
}
