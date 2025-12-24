import pytest

from autokit import sample


@pytest.fixture
def workdir(tmp_path):
    """A fresh synthetic inbox under tmp_path; returns (root, generation info)."""
    info = sample.generate_inbox(tmp_path, seed=3)
    return tmp_path, info
