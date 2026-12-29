//! Граф идентификаторов платформ (`runtime.json`): какая платформа чью сборку примет и какие пакеты она добавляет.

use super::json::Value;
use super::text::key;
use super::version::Range;
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Runtime {
    pub imports: Vec<Arc<str>>,
    /// Пакет → что добавить к нему на этой платформе. Порядок из файла.
    sets: Vec<(String, Vec<Extra>)>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Extra {
    pub name: Arc<str>,
    pub range: Range,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct RuntimeGraph {
    runtimes: HashMap<Arc<str>, Runtime>,
    pub has_supports: bool,
}

impl RuntimeGraph {
    pub fn read(json: &Value) -> Result<Self, String> {
        let mut graph = Self {
            runtimes: HashMap::new(),
            has_supports: json
                .get("supports")
                .is_some_and(|supports| !supports.entries().is_empty()),
        };
        for (name, body) in json.get("runtimes").map(Value::entries).unwrap_or_default() {
            let mut runtime = Runtime::default();
            for (name, value) in body.entries() {
                if name == "#import" {
                    let imports = value.items().iter().filter_map(Value::as_str);
                    runtime.imports = imports.map(Arc::from).collect();
                    continue;
                }
                let mut extras = Vec::new();
                for (name, range) in value.entries() {
                    let range = range
                        .as_str()
                        .and_then(Range::parse)
                        .ok_or_else(|| format!("runtime.json: invalid version '{name}'"))?;
                    extras.push(Extra {
                        name: name.as_ref().into(),
                        range,
                    });
                }
                runtime.sets.push((key(name), extras));
            }
            graph.runtimes.insert(name.as_ref().into(), runtime);
        }
        Ok(graph)
    }

    /// Граф из одних имён платформ.
    #[cfg(test)]
    pub fn of_names(names: impl IntoIterator<Item = impl AsRef<str>>) -> Self {
        Self {
            runtimes: names
                .into_iter()
                .map(|name| (Arc::from(name.as_ref()), Runtime::default()))
                .collect(),
            has_supports: false,
        }
    }

    pub fn is_empty(&self) -> bool {
        self.runtimes.is_empty() && !self.has_supports
    }

    /// `RuntimeGraph.Merge`.
    pub fn merge(self, right: &Self) -> Self {
        if self.is_empty() {
            return right.clone();
        }
        let mut merged = self;
        for (name, theirs) in &right.runtimes {
            let Some(own) = merged.runtimes.get_mut(name) else {
                merged.runtimes.insert(name.clone(), theirs.clone());
                continue;
            };
            if own.imports.is_empty() {
                own.imports.clone_from(&theirs.imports);
            }
            for (package, extras) in &theirs.sets {
                match own.sets.iter_mut().find(|(name, _)| name == package) {
                    Some((_, own)) => own.clone_from(extras),
                    None => own.sets.push((package.clone(), extras.clone())),
                }
            }
        }
        merged.has_supports |= right.has_supports;
        merged
    }

    /// Платформа и всё, что она принимает, от ближнего к дальнему.
    pub fn expand(&self, name: &str) -> Vec<Arc<str>> {
        let mut found: Vec<Arc<str>> = vec![name.into()];
        let mut seen: HashSet<Arc<str>> = found.iter().cloned().collect();
        let mut at = 0;
        while let Some(current) = found.get(at).cloned() {
            at += 1;
            if let Some(runtime) = self.runtimes.get(&current) {
                for import in &runtime.imports {
                    if seen.insert(import.clone()) {
                        found.push(import.clone());
                    }
                }
            }
        }
        found
    }

    pub fn accepts(&self, wanted: &str, provided: &str) -> bool {
        wanted == provided || self.expand(wanted).iter().any(|name| **name == *provided)
    }

    /// Что добавляет платформа к пакету: первый подходящий набор по пути расширения.
    pub fn extras(&self, runtime: &str, package: &str) -> &[Extra] {
        let package = key(package);
        let has_any = |runtime: &Runtime| runtime.sets.iter().any(|(name, _)| *name == package);
        if !self.runtimes.values().any(has_any) {
            return &[];
        }
        self.expand(runtime)
            .iter()
            .filter_map(|name| self.runtimes.get(name))
            .find_map(|runtime| runtime.sets.iter().find(|(name, _)| *name == package))
            .map_or(&[], |(_, extras)| extras)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn runtimes_expand_and_merge() {
        let text = r##"{"runtimes":{"base":{"#import":[]},"any":{"#import":["base"]},
            "linux":{"#import":["any"],"A":{"runtime.linux.A":"1.0.0"}},"linux-x64":{"#import":["linux"]}}}"##;
        let graph = RuntimeGraph::read(&Value::parse(text).unwrap()).unwrap();
        assert!(graph.accepts("linux-x64", "base"));
        assert!(!graph.accepts("linux", "linux-x64"));
        assert_eq!(&*graph.extras("linux-x64", "a")[0].name, "runtime.linux.A");
        let merged = RuntimeGraph::of_names(["linux-x64"]).merge(&graph);
        assert_eq!(merged.expand("linux-x64").len(), 4);
    }
}
