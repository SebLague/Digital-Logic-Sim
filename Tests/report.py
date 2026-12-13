"""Build per-model comparisons from raw samples without averaging percentiles across ticks."""
import csv
import statistics
from pathlib import Path


def rows(path):
    with path.open(newline="", encoding="utf-8-sig") as source:
        return list(csv.DictReader(source))


def median(samples, key):
    return statistics.median(float(s[key]) for s in samples)


def grouped(samples, *keys):
    result = {}
    for row in samples:
        key = tuple(row[k] for k in keys)
        result.setdefault(key, []).append(row)
    return result


def compare(folder):
    root = Path(__file__).resolve().parent
    lines = ["# Замеры Windows Player", "",
             "Для каждой схемы приведены медианы семи прогонов. Время в мкс. "
             "Коэффициент ускорения равен отношению TPS этапа 06 к эталону своей модели. "
             "На этапе 07 разрешена калибровка Pack64. Часть блоков при этом остаётся скалярной.", ""]
    changes = []
    for model, suffix, base in (("SimpleDLS","","Baseline/01.csv"), ("Snapshot","-snapshot","Compiler/01-snapshot.csv")):
        ref = grouped(rows(root / base), "chip")
        off = grouped(rows(folder / ("06"+suffix+".csv")), "chip")
        on = grouped(rows(folder / ("07"+suffix+".csv")), "chip")
        lines += ["## "+model, "",
                  "| Чип | Исходные TPS | TPS 06 | Ускорение | TPS 07 | p95 исходное | p50 / p95 / p99 этапа 06 |",
                  "|---|---:|---:|---:|---:|---:|---:|"]
        for key, samples in ref.items():
            a, b, c = [median(s, "tps") for s in (samples,off[key],on[key])]
            times = " / ".join(f"{median(off[key],k):.1f}" for k in ("p50_us","p95_us","p99_us"))
            lines.append(f"| {key[0]} | {a:,.0f} | {b:,.0f} | {b/a:.2f}× | {c:,.0f} | {median(samples,'p95_us'):.1f} | {times} |".replace(",", " "))
            for stages, before, after in (("01 → 06",samples,off[key]),("06 → 07",off[key],on[key])):
                for metric in ("tps","p50_us","p95_us"):
                    x, y = median(before,metric), median(after,metric)
                    if (y < .95*x if metric=="tps" else y > 1.05*x):
                        changes.append(f"| {model} | {key[0]} | {stages} | {metric} | {x:.1f} | {y:.1f} |")
        lines.append("")
    lines += ["## Ухудшения свыше 5%", "",
              "Автоматический список для разбора. У этапа 07 есть разрешение на упаковку. "
              "По одной разнице во времени нельзя установить, что упаковка сработала. "
              "Шаг таймера в этом прогоне равен 0,1 мкс.", "",
              "| Модель | Чип | Этапы | Метрика | До | После |", "|---|---|---|---|---:|---:|", *changes, ""]
    if (folder / "publication.csv").exists():
        lines += ["## Передача состояния в представление", "",
                  "В этом отдельном сценарии корневой чип обновляется после каждого тика. "
                  "Полный интервал включает входы, тик и копирование состояния. Времени рендеринга здесь нет.", "",
                  "| Модель | Чип | Полный интервал p50 / p95 / p99 | Только публикация p50 / p95 / p99 |",
                  "|---|---|---:|---:|"]
        for (model,chip), samples in grouped(rows(folder / "publication.csv"),"model","chip").items():
            def times(prefix):
                return " / ".join(f"{median(samples,prefix+k):.1f}" for k in ("p50_us","p95_us","p99_us"))
            lines.append(f"| {model} | {chip} | {times('')} | {times('publish_')} |")
    if (folder / "synthetic.csv").exists():
        samples = rows(folder / "synthetic.csv")
        trials = [r for r in samples if r["pack"]=="True"]
        accepted = [r for r in trials if r["accepted"]=="True"]
        lines += ["", "## Синтетика", "",
                  f"Pack64 применён в {len(accepted)} из {len(trials)} повторов с разрешённой упаковкой. "
                  "Для каждой строки взята медиана семи запусков.", "",
                  "| Глубина | Перестановка | Активность | TPS без Pack64 | TPS с разрешением | Применён в повторах |",
                  "|---:|---|---:|---:|---:|---:|"]
        for key, group in grouped(samples,"depth","permuted","activity").items():
            a,b=[median([s for s in group if s["pack"]==p],"tps") for p in ("False","True")]
            lines.append(f"| {key[0]} | {key[1]} | {key[2]}% | {a:.0f} | {b:.0f} | {sum(s['accepted']=='True' for s in group)} |")
    (folder / "comparison.md").write_text("\n".join(lines)+"\n",encoding="utf-8")
