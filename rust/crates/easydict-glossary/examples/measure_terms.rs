use easydict_glossary::*;
fn main() {
    let input = "The GPU processes a batch of data. 这是一个截图翻译示例。GPU processing 123.\n"
        .repeat(100);
    let rules = (0..1000)
        .map(|i| format!("Term{i} => 示例{i}\n"))
        .collect::<String>()
        + "GPU => 显卡";
    let terms = Glossary::from(parse_terms(&rules));
    let mut samples = vec![];
    for _ in 0..11 {
        let start = std::time::Instant::now();
        let output = terms.replace(&input);
        samples.push(start.elapsed());
        assert_eq!(output, input.replace("GPU", "显卡"));
    }
    samples.sort();
    println!("{} bytes, median {:?}", input.len(), samples[5]);
}
