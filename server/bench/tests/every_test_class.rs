//! `docs/rust/TESTS.md` names every C# test class: what none of it says anything about would be lost without a word.

use std::collections::BTreeSet;
use std::path::{Path, PathBuf};

fn repository() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../..")
}

fn sources(directory: &Path, out: &mut Vec<PathBuf>) {
    for entry in std::fs::read_dir(directory).expect("a directory of the repository") {
        let path = entry.expect("an entry").path();
        let name = path.file_name().expect("a name").to_string_lossy().into_owned();
        if path.is_dir() {
            if !matches!(name.as_str(), "bin" | "obj" | "TestResults") {
                sources(&path, out);
            }
        } else if name.ends_with(".cs") {
            out.push(path);
        }
    }
}

/// The classes of a source, of those that stand in no other, which have tests in them.
fn classes_with_tests(code: &str) -> BTreeSet<String> {
    let mut classes = BTreeSet::new();
    let mut class = None;
    for line in code.lines() {
        if line.starts_with(|c: char| c.is_ascii_alphabetic())
            && let Some((_, rest)) = line.split_once("class ")
        {
            class = rest.split(|c: char| !c.is_alphanumeric() && c != '_').next().map(str::to_string);
        }
        let attribute = line.trim_start();
        if ["[Fact", "[Theory", "[WindowsFact", "[Benchmark"].iter().any(|a| attribute.starts_with(a)) {
            classes.extend(class.clone());
        }
    }
    classes
}

#[test]
fn every_test_class_has_its_line() {
    let table = std::fs::read_to_string(repository().join("docs/rust/TESTS.md")).expect("the table");
    let named: BTreeSet<&str> = table.lines().filter_map(|l| l.strip_prefix("| `")?.split('`').next()).collect();
    let mut files = Vec::new();
    sources(&repository().join("tests"), &mut files);
    let mut missing = Vec::new();
    let mut seen = 0;
    for file in files {
        let code = std::fs::read_to_string(&file).expect("a source");
        for class in classes_with_tests(&code) {
            seen += 1;
            if !named.contains(class.as_str()) {
                missing.push(format!("{class} of {}", file.file_name().expect("a name").to_string_lossy()));
            }
        }
    }
    assert!(seen > 500, "only {seen} test classes were found");
    assert!(missing.is_empty(), "not in docs/rust/TESTS.md: {missing:#?}");
}

#[test]
fn a_class_inside_another_is_a_part_of_it() {
    let code = "public sealed class OuterTests : IDisposable\n{\n    private sealed class Inner { }\n    [Fact]\n    public void A() { }\n}\n\
                public class Helper\n{\n}\n";
    assert_eq!(classes_with_tests(code).into_iter().collect::<Vec<_>>(), ["OuterTests"]);
}
