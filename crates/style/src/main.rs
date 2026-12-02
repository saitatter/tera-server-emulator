// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::BTreeSet, env, fs, io, path::Path, process::ExitCode};

use proc_macro2::Span;
use syn::{ImplItem, Item, TraitItem, spanned::Spanned, visit::Visit};

struct Spacing<'a> {
    lines: Vec<&'a str>,
    insert_after: BTreeSet<usize>,
}

impl Spacing<'_> {
    fn check(&mut self, siblings: impl IntoIterator<Item = (Span, bool)>) {
        let mut previous: Option<(Span, bool)> = None;
        for (span, needs_space) in siblings {
            if let Some((before, previous_needs_space)) = previous
                && (previous_needs_space || needs_space)
            {
                let end_line = before.end().line;
                let start_line = span.start().line;
                if end_line < start_line
                    && !self.lines[end_line..start_line - 1]
                        .iter()
                        .any(|line| line.trim().is_empty())
                {
                    self.insert_after.insert(end_line);
                }
            }
            previous = Some((span, needs_space));
        }
    }

    fn check_items(&mut self, items: &[Item]) {
        self.check(items.iter().map(|item| {
            let needs_space = matches!(
                item,
                Item::Fn(_)
                    | Item::Struct(_)
                    | Item::Enum(_)
                    | Item::Impl(_)
                    | Item::Trait(_)
                    | Item::Union(_)
            ) || matches!(item, Item::Mod(module) if module.content.is_some());
            (item.span(), needs_space)
        }));
    }
}

impl<'ast> Visit<'ast> for Spacing<'_> {
    fn visit_file(&mut self, file: &'ast syn::File) {
        self.check_items(&file.items);
        syn::visit::visit_file(self, file);
    }

    fn visit_item_mod(&mut self, module: &'ast syn::ItemMod) {
        if let Some((_, items)) = &module.content {
            self.check_items(items);
        }
        syn::visit::visit_item_mod(self, module);
    }

    fn visit_item_impl(&mut self, item: &'ast syn::ItemImpl) {
        self.check(
            item.items
                .iter()
                .map(|member| (member.span(), matches!(member, ImplItem::Fn(_)))),
        );
        syn::visit::visit_item_impl(self, item);
    }

    fn visit_item_trait(&mut self, item: &'ast syn::ItemTrait) {
        self.check(item.items.iter().map(|member| {
            (
                member.span(),
                matches!(member, TraitItem::Fn(method) if method.default.is_some()),
            )
        }));
        syn::visit::visit_item_trait(self, item);
    }
}

fn process(path: &Path, fix: bool) -> io::Result<bool> {
    if path.is_dir() {
        let mut any = false;
        let mut entries = fs::read_dir(path)?.collect::<io::Result<Vec<_>>>()?;
        entries.sort_by_key(|entry| entry.file_name());
        for entry in entries {
            if !entry.file_type()?.is_symlink() {
                any |= process(&entry.path(), fix)?;
            }
        }
        return Ok(any);
    }
    if path.extension().is_none_or(|extension| extension != "rs") {
        return Ok(false);
    }

    let text = fs::read_to_string(path)?;
    let file = syn::parse_file(&text).map_err(|error| {
        io::Error::new(
            io::ErrorKind::InvalidData,
            format!("{}: {error}", path.display()),
        )
    })?;
    let mut spacing = Spacing {
        lines: text.lines().collect(),
        insert_after: BTreeSet::new(),
    };
    spacing.visit_file(&file);
    if spacing.insert_after.is_empty() {
        return Ok(false);
    }
    if fix {
        let mut formatted = String::new();
        for (index, line) in text.split_inclusive('\n').enumerate() {
            formatted.push_str(line);
            if spacing.insert_after.contains(&(index + 1)) {
                formatted.push_str(if line.ends_with("\r\n") { "\r\n" } else { "\n" });
            }
        }
        fs::write(path, formatted)?;
        println!("Updated {}", path.display());
    } else {
        for line in spacing.insert_after {
            eprintln!(
                "{}:{line}: insert a blank line after this item",
                path.display()
            );
        }
    }
    Ok(true)
}

fn main() -> io::Result<ExitCode> {
    let args: Vec<_> = env::args().skip(1).collect();
    let fix = match args.as_slice() {
        [] => false,
        [arg] if arg == "--check" => false,
        [arg] if arg == "--fix" => true,
        _ => {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "usage: cargo style [--check | --fix]",
            ));
        }
    };
    let cwd = env::current_dir()?;
    let root = cwd
        .ancestors()
        .find(|dir| dir.join("crates/style/Cargo.toml").is_file())
        .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "run from the Cargo workspace"))?;
    let changed = process(&root.join("crates"), fix)?;
    Ok(if changed && !fix {
        ExitCode::FAILURE
    } else {
        ExitCode::SUCCESS
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn spacing_uses_syntax_and_keeps_documentation_attached() {
        let source = r##"const FAKE: &str = r#"fn fake() {}
fn another() {}"#;

struct Example;

impl Example {
    fn first() {}
    /// Documentation for the next method.
    fn second() {}

    fn third() {}
}
"##;
        let mut spacing = Spacing {
            lines: source.lines().collect(),
            insert_after: BTreeSet::new(),
        };
        spacing.visit_file(&syn::parse_file(source).unwrap());
        assert_eq!(spacing.insert_after, BTreeSet::from([7]));
    }
}
