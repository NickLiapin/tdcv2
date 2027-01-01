//! What happens to a value after it is drawn: `anomaly=` spikes it, `missing=` blanks it, `mask=` and
//! `case=` spell it.
//!
//! The two shares are exact, as every share of the language is. Which values are spiked and which are
//! blanked is dealt from decks (`#anom` and `#miss` of the column's stream), read at the number of the
//! value in its column: the row's number in its group, or the element's among the elements of a list
//! column. `missing_when=` picks the values that may go missing, and those are numbered on their own,
//! in the order of the file, so the share is a share of them.
//!
//! One file for every engine. The in-memory one finishes a column it holds
//! ([`Modifiers::finish_values`]), the streaming ones a row at a time
//! ([`stream_modifiers`](super::stream_modifiers)), and both ask the same decks. The port of the
//! reference's `sequence/modifiers.ts`.

use std::borrow::Cow;
use std::rc::Rc;
use std::sync::Arc;

use super::memory::{self, Neighbours};
use super::per_row::Draws;
use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::format::transforms;
use crate::format::whitespace::Trimmed;
use crate::generators::date_offset::{Instant, NO_DATE};
use crate::generators::imperfections::{self, Anomaly, Missing};
use crate::generators::repeat;
use crate::model::Gen;
use crate::sequence::distinct_repair::fresh_element;

/// What `anomaly=` and `missing=` dealt to one value.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub struct Fate {
    pub spiked: bool,
    pub blank: bool,
    /// Did `missing_when="_value > 5"` pick the value? Noted where the condition asks about the value
    /// itself: another one drawn in its place has to be answered the same, or the share would be a
    /// share of other rows. `None` anywhere else.
    pub eligible: Option<bool>,
}

/// The modifiers of one generator; the default has none of them.
#[derive(Clone, Debug, Default)]
pub(super) struct Modifiers {
    anomaly: Option<Anomaly>,
    /// A `missing=` above zero.
    missing: Option<Missing>,
    mask: Option<String>,
    case: Option<String>,
}

impl Modifiers {
    /// `None` when the generator prints what it drew.
    pub fn of(gen: &Gen) -> EngineResult<Option<Self>> {
        let own = Self {
            anomaly: imperfections::parse_anomaly(&gen.attrs)?,
            missing: imperfections::parse_missing(&gen.attrs)?.filter(|m| m.probability > 0.0),
            mask: gen.attr("mask").map(str::to_string),
            case: gen
                .attr("case")
                .filter(|case| transforms::is_case_transform(case))
                .map(str::to_string),
        };
        let any = own.deals() || own.mask.is_some() || own.case.is_some();
        Ok(any.then_some(own))
    }

    /// Does it change any value, and not only the spelling?
    pub fn deals(&self) -> bool {
        self.anomaly.is_some() || self.missing.is_some()
    }

    /// Is there an `anomaly=` at all, if only of zero?
    pub fn spikes(&self) -> bool {
        self.anomaly.is_some()
    }

    pub fn blanks(&self) -> bool {
        self.missing.is_some()
    }

    /// The condition that picks the values that may go missing.
    pub fn when(&self) -> Option<&str> {
        self.missing.as_ref()?.when.as_deref()
    }

    /// The decks of a column. `key` is asked only when there is a share to deal: a build without a key
    /// pays a draw for one.
    pub fn decks_of(&self, mut key: impl FnMut() -> Draws) -> EngineResult<FateDecks> {
        let (anomaly, missing) = (&self.anomaly, &self.missing);
        Ok(FateDecks {
            spiked: Dealer::of(anomaly.map_or(0.0, |a| a.probability), "#anom", &mut key)?,
            blank: Dealer::of(
                missing.as_ref().map_or(0.0, |m| m.probability),
                "#miss",
                &mut key,
            )?,
        })
    }

    /// The outlier this value becomes; `None` when it was not picked, or stays what it was: a spike
    /// multiplies a number, and leaves any other text alone.
    fn spike_of(&self, raw: &str, spiked: bool) -> Option<String> {
        let anomaly = self.anomaly.filter(|_| spiked)?;
        imperfections::spike_of(raw, anomaly.factor)
    }

    /// The value as the spike left it.
    pub fn after_spike<'r>(&self, raw: &'r str, spiked: bool) -> Cow<'r, str> {
        self.spike_of(raw, spiked)
            .map_or(Cow::Borrowed(raw), Cow::Owned)
    }

    /// What is printed of a value that was dealt `fate`, and what `anomaly_flag=` says of it: that the
    /// spike changed it, and that it is there to be seen. A selected text, or a zero, stays what it
    /// was, and a label beside it would teach a detector an outlier that is not one.
    pub fn printed(&self, raw: String, fate: Fate) -> EngineResult<(String, bool)> {
        if let Some(missing) = self.missing.as_ref().filter(|_| fate.blank) {
            return Ok((self.spelled(missing.token.clone())?, false));
        }
        let spike = self.spike_of(&raw, fate.spiked);
        let outlier = spike.is_some();
        Ok((self.spelled(spike.unwrap_or(raw))?, outlier))
    }

    /// `mask=` and then `case=`, which reach the same code the `|upper` and `|mask:` filters do so the
    /// three ways of asking cannot drift apart.
    pub fn spelled(&self, text: String) -> EngineResult<String> {
        transforms::format_cell(self.mask.as_deref(), self.case.as_deref(), text)
    }

    /// A list whose first element is number `start` of its column. Under `distinct="true"` it is the
    /// finished texts that differ; a blank is not a value and may repeat. `held` is what the elements
    /// were dealt, when the cell is drawn again.
    pub fn finish_list(
        &self,
        gen_type: &str,
        drawn: RawList<'_>,
        decks: &FateDecks,
        start: u64,
        held: Option<&[Fate]>,
    ) -> EngineResult<FinishedList> {
        let again = drawn.again;
        let mut list = FinishedList {
            texts: Vec::with_capacity(drawn.raws.len()),
            outliers: Vec::with_capacity(drawn.raws.len()),
        };
        let mut values = 0;
        for (k, raw) in drawn.raws.into_iter().enumerate() {
            let fate = held.map_or_else(|| decks.at(start + k as u64), |fates| fates[k]);
            let (mut text, mut outlier) = self.printed(raw, fate)?;
            if let Some(again) = again.as_ref().filter(|_| !fate.blank) {
                if list.texts.contains(&text) {
                    let redraw = |suffix: &str| self.printed(again(k, suffix)?, fate);
                    (text, outlier) = fresh_element(&list.texts, values, gen_type, redraw)?;
                }
            }
            values += usize::from(!fate.blank);
            list.texts.push(text);
            list.outliers.push(outlier);
        }
        Ok(list)
    }

    /// A column of single values, finished in place. A value left blank has no date and is no outlier.
    ///
    /// `beside` is what `missing_when=` reads: the columns beside this one, and the rows the values
    /// stand on. `held` is what the value was dealt, when this is the build of a cell drawn again.
    /// `key` names the stream the decks are dealt on.
    pub fn finish_values(
        &self,
        values: &mut [String],
        beside: Neighbours<'_>,
        held: Option<Fate>,
        key: impl FnMut() -> Draws,
        out: Notes<'_>,
    ) -> EngineResult<()> {
        let Notes {
            mut eligible,
            mut labels,
            mut instants,
        } = out;
        if !self.deals() {
            for value in values.iter_mut() {
                *value = self.spelled(std::mem::take(value))?;
            }
            if let Some(labels) = labels {
                labels.extend(values.iter().map(|_| label_of(false)));
            }
            return Ok(());
        }
        // A cell drawn again keeps what it was dealt.
        let decks = match held {
            Some(fate) => FateDecks::holding(fate),
            None => self.decks_of(key)?,
        };
        let when = self.when();
        let mut number = 0;
        for (i, value) in values.iter_mut().enumerate() {
            let spiked = decks.spiked.hits(i as u64);
            let may = match when {
                None => true,
                Some(when) => {
                    let own = self.after_spike(value, spiked);
                    memory::missing_eligible(when, beside.siblings, beside.row_at(i), &own)?
                }
            };
            if let Some(eligible) = eligible.as_deref_mut() {
                eligible.push(may);
            }
            let mut blank = may && decks.blank.hits(number);
            number += u64::from(may);
            // A value the condition answers otherwise about would change the share among those it
            // picks.
            if let Some(eligible) = held.and_then(|fate| fate.eligible) {
                blank = may != eligible;
            }
            if let Some(instant) = instants.as_deref_mut().and_then(|all| all.get_mut(i)) {
                if blank {
                    *instant = instant.map(|_| NO_DATE);
                }
            }
            let fate = Fate {
                spiked,
                blank,
                eligible: None,
            };
            let (text, outlier) = self.printed(std::mem::take(value), fate)?;
            *value = text;
            if let Some(labels) = labels.as_deref_mut() {
                labels.push(label_of(outlier));
            }
        }
        Ok(())
    }
}

/// Where a finished column says what is known of its values beside their texts.
#[derive(Default)]
pub(super) struct Notes<'a> {
    /// Takes which of the values the condition of `missing_when=` picked.
    pub eligible: Option<&'a mut Vec<bool>>,
    /// Takes the label of each value.
    pub labels: Option<&'a mut Vec<String>>,
    /// The date behind each value, one for one.
    pub instants: Option<&'a mut Vec<Instant>>,
}

/// Does this generator deal a spike or a blank, so that a redraw has one to keep?
pub(super) fn deals_fates(gen: &Gen) -> EngineResult<bool> {
    let spikes = imperfections::parse_anomaly(&gen.attrs)?.is_some_and(|a| a.probability > 0.0);
    let blanks = imperfections::parse_missing(&gen.attrs)?.is_some_and(|m| m.probability > 0.0);
    Ok(spikes || blanks)
}

/// The companion column `anomaly_flag=` names, when there is an `anomaly=` to label.
pub(super) fn flag_name_of(gen: &Gen) -> EngineResult<Option<String>> {
    let name = gen.attr("anomaly_flag").map(Trimmed::trimmed);
    let Some(name) = name.filter(|name| !name.is_empty()) else {
        return Ok(None);
    };
    Ok(imperfections::parse_anomaly(&gen.attrs)?.map(|_| name.to_string()))
}

/// A label as a column prints it.
pub(super) fn label_of(outlier: bool) -> String {
    if outlier { "true" } else { "false" }.to_string()
}

/// Which values of a column are spiked and which are blanked, by their numbers.
#[derive(Clone, Debug)]
pub(super) struct FateDecks {
    spiked: Dealer,
    blank: Dealer,
}

impl FateDecks {
    /// A single value that is drawn again was not left blank.
    fn holding(fate: Fate) -> Self {
        Self {
            spiked: match fate.spiked {
                true => Dealer::Always,
                false => Dealer::Never,
            },
            blank: Dealer::Never,
        }
    }

    pub fn is_spiked(&self, number: u64) -> bool {
        self.spiked.hits(number)
    }

    pub fn is_blank(&self, number: u64) -> bool {
        self.blank.hits(number)
    }

    /// Is there a share to deal at all?
    pub fn deal_any(&self) -> bool {
        !matches!((&self.spiked, &self.blank), (Dealer::Never, Dealer::Never))
    }

    /// What a cell of one value keeps when it is drawn again: it was not left blank.
    pub fn of_value(&self, number: u64, eligible: Option<bool>) -> Rc<[Fate]> {
        Rc::new([Fate {
            spiked: self.is_spiked(number),
            blank: false,
            eligible,
        }])
    }

    /// The same of a list whose first element is number `start`: an element may have been left
    /// blank, and stays so.
    pub fn of_list(&self, keep: usize, start: u64) -> Rc<[Fate]> {
        (start..start + keep as u64)
            .map(|slot| self.at(slot))
            .collect()
    }

    fn at(&self, number: u64) -> Fate {
        Fate {
            spiked: self.is_spiked(number),
            blank: self.is_blank(number),
            eligible: None,
        }
    }
}

/// One of the two shares, dealt.
#[derive(Clone, Debug)]
enum Dealer {
    Never,
    Always,
    /// Its first card is a hit.
    Deck(Deck),
}

impl Dealer {
    fn of(p: f64, purpose: &str, key: &mut dyn FnMut() -> Draws) -> EngineResult<Self> {
        if p <= 0.0 {
            return Ok(Self::Never);
        }
        if p >= 1.0 {
            return Ok(Self::Always);
        }
        let Draws { seed, id } = key();
        let weights: Arc<[u64]> = Arc::from(deck::decimal_weights(&[p, 1.0 - p]));
        let key = deck::permute_key(&seed, &format!("{id}{purpose}"));
        Ok(Self::Deck(deck::deck_with(&weights, key)?))
    }

    fn hits(&self, number: u64) -> bool {
        match self {
            Self::Never => false,
            Self::Always => true,
            Self::Deck(deck) => deck.category_at(number) == 0,
        }
    }
}

/// Draws element `k` of a list again, on the sub-stream the suffix names.
pub(super) type ElementAgain<'a> = Box<dyn Fn(usize, &str) -> EngineResult<String> + 'a>;

/// A list as it was drawn.
pub(super) struct RawList<'a> {
    pub raws: Vec<String>,
    /// For `distinct="true"` over a generator that has no list to pick from.
    pub again: Option<ElementAgain<'a>>,
}

impl RawList<'_> {
    pub fn of(raws: Vec<String>) -> Self {
        Self { raws, again: None }
    }
}

/// The elements of a list as they are printed, and whether each is an outlier.
#[derive(Clone, Debug, Default)]
pub(super) struct FinishedList {
    texts: Vec<String>,
    outliers: Vec<bool>,
}

impl FinishedList {
    pub fn joined(&self, spec: &repeat::Spec) -> EngineResult<String> {
        repeat::join(&self.texts, spec)
    }

    /// A parallel list of true/false, never a running total — accumulating it would mean nothing — so
    /// it joins with the separator alone.
    pub fn labels(&self, separator: &str) -> String {
        let labels: Vec<String> = self.outliers.iter().map(|on| label_of(*on)).collect();
        labels.join(separator)
    }
}
