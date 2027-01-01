//! Read CLI metadata without starting a translation or sending user text.
use super::*;

fn parse(engine: u8, output: &str) -> Vec<String> {
    let mut models = Vec::new();
    let mut seen = HashSet::new();
    let mut add = |name: &str| {
        let name = name.trim();
        if valid(name) && seen.insert(name.to_ascii_lowercase()) {
            models.push(name.to_owned());
        }
    };
    if engine == CLAUDE {
        if let Some((_, section)) = output.split_once("--model <model>") {
            let section = section.split("\n  -").next().unwrap_or_default();
            let mut parts = section.split('\'').skip(1);
            while let (Some(alias), Some(_)) = (parts.next(), parts.next()) {
                add(alias);
            }
        }
        for alias in ["sonnet", "haiku", "opus"] {
            add(alias);
        }
    } else {
        for model in [DEFAULT_CODEX, "gpt-5.6-terra", "gpt-5.6-sol"] {
            add(model);
        }
        if let Ok(root) = serde_json::from_str::<serde_json::Value>(output)
            && let Some(entries) = root["models"].as_array()
        {
            for item in entries {
                if matches!(item["visibility"].as_str(), Some("hide" | "hidden")) {
                    continue;
                }
                if let Some(name) = ["slug", "id", "name"]
                    .iter()
                    .filter_map(|key| item[*key].as_str())
                    .find(|name| valid(name.trim()))
                {
                    add(name);
                }
            }
        }
    }
    models
}

impl Config {
    pub fn models(
        &self,
        engine: u8,
        cancel: &dyn Fn() -> bool,
    ) -> Result<Vec<String>, &'static str> {
        if !self.enabled {
            return Err("请先确认允许该账户调用命令行程序");
        }
        let path = locate(engine, &self.path)?;
        if engine == COPILOT {
            return copilot::models(&path, cancel);
        }
        let args: &[&str] = if engine == CLAUDE {
            &["--help"]
        } else {
            &["debug", "models"]
        };
        let dir = WorkDir::new()?;
        let mut output = String::new();
        runner::run(
            &path,
            &dir,
            args,
            String::new(),
            Duration::from_secs(15),
            cancel,
            |line| {
                output.push_str(line);
                output.push('\n');
                Ok(())
            },
        )?;
        Ok(parse(engine, &output))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_documented_aliases_and_visible_valid_models() {
        assert_eq!(
            parse(
                CLAUDE,
                "  --model <model> 'custom' 'Haiku' 'bad model' 'custom'\n  --other 'junk'"
            ),
            ["custom", "Haiku", "sonnet", "opus"]
        );
        let models = parse(
            CODEX,
            r#"{"models":[{"slug":"hide-me","visibility":"hidden"},{"slug":"x","id":"y"},{"name":"X"},{"id":"a b","name":"ok"},{"name":"--arg"}]}"#,
        );
        assert_eq!(&models[3..], ["x", "ok"]);
        assert_eq!(parse(CODEX, "not-json").len(), 3);
    }
}
