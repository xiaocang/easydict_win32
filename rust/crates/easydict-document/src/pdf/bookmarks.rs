//! Carry only titles and local navigation into the new PDF. Never copy
//! action dictionaries, embedded files or references to the source page tree.
use krilla::{
    destination::XyzDestination,
    geom::Point,
    outline::{Outline, OutlineNode},
};
use lopdf::{Dictionary, Document, Object, ObjectId};
use std::collections::{HashMap, HashSet};

pub(super) struct Bookmark {
    title: String,
    sheet: usize,
    open: bool,
    children: Vec<Bookmark>,
}

impl Bookmark {
    fn render(&self, starts: &[usize]) -> OutlineNode {
        let dest = XyzDestination::new(starts[self.sheet], Point::from_xy(0., 0.));
        let mut node = OutlineNode::new(self.title.clone(), dest).with_open(self.open);
        for child in &self.children {
            node.push_child(child.render(starts));
        }
        node
    }
}

pub(super) fn attach(doc: &mut krilla::Document, items: &[Bookmark], starts: &[usize]) {
    if items.is_empty() {
        return;
    }
    let mut root = Outline::new();
    for item in items {
        root.push_child(item.render(starts));
    }
    doc.set_outline(root);
}

type Pages = HashMap<ObjectId, usize>;
type Names<'a> = HashMap<&'a [u8], usize>;

fn key(obj: &Object) -> Option<&[u8]> {
    match obj {
        Object::String(s, _) | Object::Name(s) => Some(s),
        _ => None,
    }
}

// PDF destinations may be explicit arrays, indirect dictionaries with /D,
// or names. Resolve page references only against the selected source pages.
fn target(doc: &Document, value: &Object, pages: &Pages, names: &Names) -> Option<usize> {
    let mut value = doc.dereference(value).ok()?.1;
    if let Ok(dict) = value.as_dict() {
        value = dict.get_deref(b"D", doc).ok()?;
    }
    if let Ok(array) = value.as_array() {
        return pages.get(&array.first()?.as_reference().ok()?).copied();
    }
    names.get(key(value)?).copied()
}

// Indirect child arrays can themselves be shared or cyclic. Visit each
// once to avoid repeatedly expanding the same list on malformed input.
fn array_once<'a>(
    doc: &'a Document,
    node: &'a Dictionary,
    key: &[u8],
    seen: &mut HashSet<ObjectId>,
) -> Option<&'a [Object]> {
    let (id, value) = doc.dereference(node.get(key).ok()?).ok()?;
    if id.is_some_and(|id| !seen.insert(id)) {
        return None;
    }
    value.as_array().ok().map(Vec::as_slice)
}

fn named<'a>(doc: &'a Document, catalog: &'a Dictionary, pages: &Pages) -> Names<'a> {
    let mut names = Names::new();
    if let Ok(dict) = doc.get_dict_in_dict(catalog, b"Dests") {
        for (name, value) in dict.iter() {
            if let Some(page) = target(doc, value, pages, &names) {
                names.insert(name, page);
            }
        }
    }
    let Ok(tree) = doc
        .get_dict_in_dict(catalog, b"Names")
        .and_then(|d| d.get(b"Dests"))
    else {
        return names;
    };
    let mut pending = vec![tree];
    let mut seen = HashSet::new();
    while let Some(obj) = pending.pop() {
        let Ok((id, object)) = doc.dereference(obj) else {
            continue;
        };
        if id.is_some_and(|id| !seen.insert(id)) {
            continue;
        }
        let Ok(node) = object.as_dict() else { continue };
        if let Some(pairs) = array_once(doc, node, b"Names", &mut seen) {
            for pair in pairs.chunks_exact(2) {
                if let Ok((_, name)) = doc.dereference(&pair[0])
                    && let Some(name) = key(name)
                    && let Some(page) = target(doc, &pair[1], pages, &names)
                {
                    names.insert(name, page);
                }
            }
        }
        if let Some(kids) = array_once(doc, node, b"Kids", &mut seen) {
            pending.extend(kids);
        }
    }
    names
}

struct Reader<'a> {
    doc: &'a Document,
    pages: Pages,
    names: Names<'a>,
    visited: HashSet<ObjectId>,
}

impl Reader<'_> {
    fn destination(&self, node: &Dictionary) -> Option<usize> {
        let value = if let Ok(value) = node.get(b"Dest") {
            value
        } else {
            let action = self.doc.get_dict_in_dict(node, b"A").ok()?;
            if action.get_deref(b"S", self.doc).ok()?.as_name().ok()? != b"GoTo" {
                return None;
            }
            action.get(b"D").ok()?
        };
        target(self.doc, value, &self.pages, &self.names)
    }

    fn level(&mut self, parent: &Dictionary, depth: usize) -> Vec<Bookmark> {
        let mut items = Vec::new();
        if depth >= 64 {
            return items;
        }
        let mut next = parent.get(b"First").ok();
        while let Some(obj) = next {
            let Ok((id, object)) = self.doc.dereference(obj) else {
                break;
            };
            if id.is_some_and(|id| !self.visited.insert(id)) {
                break;
            }
            let Ok(node) = object.as_dict() else { break };
            next = node.get(b"Next").ok();
            let children = self.level(node, depth + 1);
            // A section outside the requested range can still group selected pages.
            let Some(sheet) = self
                .destination(node)
                .or_else(|| children.first().map(|c| c.sheet))
            else {
                continue;
            };
            let title = node.get_deref(b"Title", self.doc).ok().and_then(title);
            let Some(title) = title.filter(|s| !s.trim().is_empty()) else {
                items.extend(children);
                continue;
            };
            let open = node
                .get_deref(b"Count", self.doc)
                .and_then(Object::as_i64)
                .is_ok_and(|n| n > 0);
            items.push(Bookmark {
                title,
                sheet,
                open,
                children,
            });
        }
        items
    }
}

fn title(obj: &Object) -> Option<String> {
    let bytes = obj.as_str().ok()?;
    if let Ok(text) = std::str::from_utf8(bytes) {
        return Some(text.trim_start_matches('\u{feff}').to_owned());
    }
    lopdf::decode_text_string(obj).ok()
}

pub(super) fn read(doc: &Document, selected: impl Iterator<Item = ObjectId>) -> Vec<Bookmark> {
    let Ok(catalog) = doc.catalog() else {
        return vec![];
    };
    let Ok(root) = doc.get_dict_in_dict(catalog, b"Outlines") else {
        return vec![];
    };
    let pages = selected.enumerate().map(|(i, id)| (id, i)).collect();
    let names = named(doc, catalog, &pages);
    Reader {
        doc,
        pages,
        names,
        visited: HashSet::new(),
    }
    .level(root, 0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use lopdf::{dictionary, text_string};

    #[test]
    fn damaged_outline_keeps_valid_siblings_but_never_external_actions() {
        let mut pdf = Document::with_version("1.7");
        let page = pdf.add_object(dictionary! {"Type"=>"Page"});
        let dest = pdf.add_object(Object::Array(vec![page.into(), "Fit".into()]));
        let group = pdf.new_object_id();
        let remote = pdf.new_object_id();
        let bad = pdf.new_object_id();
        let keep = pdf.new_object_id();
        let tree = pdf.new_object_id();
        let kids = pdf.add_object(Object::Array(vec![tree.into(), tree.into()]));
        pdf.objects.insert(tree, dictionary! {"Kids"=>kids}.into());
        pdf.objects.insert(
            group,
            dictionary! {"Title"=>text_string("Part"),"First"=>remote,"Count"=>-1}.into(),
        );
        pdf.objects.insert(remote,dictionary!{"Title"=>text_string("External"),"A"=>dictionary!{"S"=>"GoToR","D"=>dest,"F"=>text_string("other.pdf")},"Next"=>bad}.into());
        pdf.objects.insert(
            bad,
            dictionary! {"Title"=>text_string("Unknown"),"Dest"=>"missing","Next"=>keep}.into(),
        );
        pdf.objects.insert(
            keep,
            dictionary! {"Title"=>text_string("保留"),"Dest"=>dest,"Next"=>remote,"First"=>group}
                .into(),
        );
        let catalog=pdf.add_object(dictionary!{"Outlines"=>dictionary!{"First"=>group},"Names"=>dictionary!{"Dests"=>tree}});
        pdf.trailer.set("Root", catalog);
        let items = read(&pdf, std::iter::once(page));
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].title, "Part");
        assert!(!items[0].open);
        assert_eq!(items[0].children.len(), 1);
        assert_eq!(items[0].children[0].title, "保留");
        assert!(read(&pdf, std::iter::empty()).is_empty());
    }

    #[test]
    fn duplicate_titles_remain_distinct_when_selection_order_changes() {
        let mut pdf = Document::with_version("1.7");
        let a = pdf.add_object(dictionary! {"Type"=>"Page"});
        let b = pdf.add_object(dictionary! {"Type"=>"Page"});
        let second = pdf.add_object(
            dictionary! {"Title"=>text_string("Index"),"Dest"=>vec![b.into(),"Fit".into()]},
        );
        let first=pdf.add_object(dictionary!{"Title"=>text_string("Index"),"Dest"=>vec![a.into(),"Fit".into()],"Next"=>second});
        let catalog = pdf.add_object(dictionary! {"Outlines"=>dictionary!{"First"=>first}});
        pdf.trailer.set("Root", catalog);
        let items = read(&pdf, [b, a].into_iter());
        assert_eq!(items.iter().map(|i| i.sheet).collect::<Vec<_>>(), [1, 0]);
    }
}
