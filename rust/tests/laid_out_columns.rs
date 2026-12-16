//! Columns laid out over the whole run, and the labels beside them, on every engine.
//!
//! The shared cases (`cases/laid-out-columns.json`, `cases/anomaly-flag.json`) pin most of
//! this five-way. What is here are the shapes those cases do not reach on a forced engine,
//! with the bytes the reference prints for them, so a port cannot agree with itself and still
//! be wrong.

mod common;

use tdcv2::tdc::{Options, Tdc};

/// The lines a config renders on one named engine, or the refusal as text.
fn render(config: &str, engine: u8, data_paths: Vec<String>) -> Result<Vec<String>, String> {
    let run = Tdc::new(Options {
        config_string: Some(config.to_string()),
        engine: Some(engine),
        data_paths,
        ..Options::default()
    })
    .map_err(|e| e.to_string())?;
    Ok(run.text().lines().map(str::to_string).collect())
}

fn expect_on_every_engine(config: &str, data_paths: &[String], want: &[&str]) {
    let mut failures = Vec::new();
    for engine in 1..=3u8 {
        match render(config, engine, data_paths.to_vec()) {
            Ok(lines) if lines == want => {}
            Ok(lines) => failures.push(format!("engine {engine}: {lines:?}")),
            Err(e) => failures.push(format!("engine {engine} refused: {e}")),
        }
    }
    assert!(
        failures.is_empty(),
        "want {want:?}\n{}",
        failures.join("\n")
    );
}

/// A pack whose whole body is one `<gen percent=…>` is a share over the column, built as a
/// one-sequence body whose only part is that gen (stream `value#p0`). The streaming engine
/// used to refuse the shape outright, because it only knew how to plan a body that holds
/// `<sequence>`s, so a config naming engine 2 failed where the reference streams it.
#[test]
fn a_pack_whose_body_is_one_share_declaring_gen_streams_on_every_engine() {
    let root = std::env::temp_dir().join(format!("tdc-single-body-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    let person = root.join("es").join("person");
    std::fs::create_dir_all(&person).expect("temp pack folder");
    std::fs::write(
        root.join("es").join("_locale.json"),
        "{ \"code\": \"es\", \"direction\": \"ltr\" }\n",
    )
    .expect("write locale");
    std::fs::write(
        person.join("single.txt"),
        "---\naddress: es.person.single\ngenerator: tdc\nlocale: es\n---\n\
         <gen type=\"text\" value=\"AAA,BBB\" percent=\"70,30\"/>\n",
    )
    .expect("write pack");
    let config = "<tdc><env count=\"10\" seed=\"single-body\" local=\"es\">\
                  <sequence name=\"V\"><gen type=\"template\" value=\"es.person.single\"/>\
                  </sequence></env><block><line><data>${{V}}</data></line></block></tdc>";
    let roots = vec![root.display().to_string()];
    let result = std::panic::catch_unwind(|| {
        expect_on_every_engine(
            config,
            &roots,
            &[
                "AAA", "BBB", "AAA", "BBB", "AAA", "AAA", "AAA", "BBB", "BBB", "AAA",
            ],
        );
    });
    let _ = std::fs::remove_dir_all(&root);
    if let Err(panic) = result {
        std::panic::resume_unwind(panic);
    }
}

/// `anomaly_flag` labels what HAPPENED to the row: a spike multiplies a number, so a word the
/// draw selected comes back unchanged and is not an outlier. The in-memory build recorded the
/// selection instead, so a column of surnames or of letters was labelled `true` on rows whose
/// value nothing touched — beside `false` from the streaming engines on the very same row.
#[test]
fn a_word_selected_for_a_spike_is_not_labelled_an_outlier() {
    let config = "<tdc><env count=\"10\" seed=\"words\" local=\"en\">\
                  <sequence name=\"V\"><gen type=\"template\" value=\"person.lastName\" \
                  anomaly=\"0.5\" anomaly_flag=\"F\"/></sequence>\
                  <sequence name=\"R\"><gen type=\"regex\" value=\"[a-z]{3}\" anomaly=\"0.5\" \
                  anomaly_flag=\"G\"/></sequence></env>\
                  <block><line><data>${{V}}|${{F}}|${{R}}|${{G}}</data></line></block></tdc>";
    expect_on_every_engine(
        config,
        &[],
        &[
            "Spears|false|ytl|false",
            "Hill|false|ryl|false",
            "Anthony|false|prp|false",
            "Miles|false|tai|false",
            "Luna|false|shf|false",
            "Robinson|false|qsz|false",
            "Huang|false|rmp|false",
            "Ramirez|false|ozu|false",
            "Gordon|false|gdd|false",
            "Faulkner|false|pcs|false",
        ],
    );
}

/// A repeating list under `distinct="true"` CHOOSES its elements off the row's `#dist` stream
/// rather than reading dealt slots, so the label of element k has to describe the value that
/// was chosen — and an element `missing=` blanked carries no spike to label.
#[test]
fn a_distinct_listed_repeat_labels_the_elements_it_chose() {
    let config = "<tdc><env count=\"10\" seed=\"distinct-flag\" local=\"en\">\
                  <sequence name=\"T\"><gen type=\"text\" value=\"10,20,30,40,50\" \
                  repeat=\"2..4\" distinct=\"true\" anomaly=\"0.4\" anomaly_factor=\"10\" \
                  anomaly_flag=\"TF\" missing=\"0.2\"/></sequence></env>\
                  <block><line><data>${{T}}|${{TF}}</data></line></block></tdc>";
    expect_on_every_engine(
        config,
        &[],
        &[
            "100,20,300|true,false,true",
            "40,50,,30|false,false,false,false",
            "20,300|false,true",
            "400,500,30|true,true,false",
            "20,30,40,50|false,false,false,false",
            "30,,10|false,false,false",
            "40,500,10,20|false,true,false,false",
            "50,10,20|false,false,false",
            "20,300|false,true",
            "300,,200,50|true,false,true,false",
        ],
    );
}
