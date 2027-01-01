"""Compares an exported data file with the CSV export of the same recording, with the libraries that labs use.

    python3 -m pip install h5py scipy pyarrow duckdb npTDMS
    python3 check_export.py recording.csv recording.h5

The CSV file must have relative times, commas and all samples. ResearchExporterTests runs this with the Python of
DAQIFI_PYTHON, also for a recording of two devices.
"""
import csv
import json
import sys

import numpy as np


def read_csv(path):
    """The seconds, and each channel by its column header, with NaN for an empty cell."""
    with open(path, encoding="utf-8-sig", newline="") as f:
        header = next(csv.reader(f))
        data = np.genfromtxt(f, delimiter=",", ndmin=2)
    return data[:, 0], dict(zip(header[1:], data[:, 1:].T))


def read_hdf5(path):
    """(seconds, values, unit) of each channel, and the text that describes the recording."""
    import h5py

    channels = []
    with h5py.File(path, "r") as f:
        for group in [f] if "time" in f else list(f.values()):
            for name, column in group.items():
                if name == "time":
                    assert column.is_scale
                    continue
                assert column.dims[0][0].name == group["time"].name
                assert column.attrs["kind"] in ("analog", "digital")
                channels.append((group["time"][:], column[:], column.attrs.get("units")))
        return channels, dict(f.attrs)


def read_matlab(path):
    from scipy.io import loadmat

    data = loadmat(path, squeeze_me=True, struct_as_record=False)
    channels = [(np.atleast_1d(data[c.time]), np.atleast_1d(data[c.variable]), c.unit if len(c.unit) else None)
                for c in np.atleast_1d(data["channels"])]
    return channels, {name: getattr(data["recording"], name) for name in data["recording"]._fieldnames}


def read_parquet(path):
    import duckdb
    import pyarrow.parquet as pq

    table = pq.read_table(path)
    about = {key.decode(): value.decode() for key, value in table.schema.metadata.items()}
    time = table["time"].to_numpy().astype("datetime64[us]").astype("int64")
    seconds = table["seconds"].to_numpy()
    assert np.all(np.abs((time - time[0]) / 1e6 - (seconds - seconds[0])) < 2e-6)
    channels = []
    for c in json.loads(about.pop("channels")):
        values = table[c["column"]].to_numpy()
        # A second reader, which shares no code with the first.
        other = duckdb.sql(f"""select "{c['column']}" from '{path}'""").fetchnumpy()[c["column"]]
        assert np.array_equal(np.ma.filled(other, np.nan), values, equal_nan=True)
        channels.append((seconds, values, c.get("unit")))
    return channels, about


def read_tdms(path):
    from nptdms import TdmsFile

    data = TdmsFile.read(path)
    channels = []
    for group in data.groups():
        time = group["time"][:]
        for channel in group.channels()[1:]:
            if "wf_increment" in channel.properties:
                assert np.allclose(channel.time_track(), time - time[0], rtol=0, atol=channel.properties["wf_increment"] / 5)
            channels.append((time, channel[:], channel.properties.get("unit_string")))
    return channels, data.properties


READERS = {"h5": read_hdf5, "mat": read_matlab, "parquet": read_parquet, "tdms": read_tdms}


def main(csv_path, path):
    seconds, columns = read_csv(csv_path)
    channels, about = READERS[path.rsplit(".", 1)[1]](path)
    assert len(channels) == len(columns), (len(channels), len(columns))
    left = dict(columns)
    for time, values, unit in channels:
        has = ~np.isnan(values)
        match = next((h for h, c in left.items()
                      if np.array_equal(seconds[~np.isnan(c)], time[has]) and np.array_equal(c[~np.isnan(c)], values[has])), None)
        assert match, f"no column of the CSV file has the values of a channel with unit {unit}"
        assert match.endswith(f"({unit})" if unit else "(0/1)"), (match, unit)
        del left[match]
    print(f"OK: {len(channels)} channels, {sum(len(v) for _, v, _ in channels)} values, {about}")


if __name__ == "__main__":
    main(*sys.argv[1:])
