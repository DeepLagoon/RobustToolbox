import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("analyze_memory", Path(__file__).with_name("analyze-memory.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class HeapStatisticsTests(unittest.TestCase):
    def test_handle_and_finalizer_subsets_do_not_overwrite_heap_totals(self):
        text = """Statistics:
MT Count TotalSize Class Name
7ffa1234 1,200 24,000 System.Object
7ffa5678 2 128 Free
Total 1,202 objects, 24,128 bytes
Statistics:
7ffa1234 3 60 System.Object
Total 3 objects
"""
        rows = module.statistics(text)
        self.assertEqual(rows["System.Object"], {"count": 1200, "shallow_bytes": 24000})
        self.assertEqual(rows["Free"]["shallow_bytes"], 128)

    def test_same_type_in_multiple_load_contexts_is_aggregated(self):
        rows = module.statistics("Statistics:\n1abc 2 40 App.Cache\n2abc 3 60 App.Cache\nTotal 5 objects")
        self.assertEqual(rows["App.Cache"], {"count": 5, "shallow_bytes": 100})

    def test_missing_heap_statistics_is_not_a_successful_empty_census(self):
        self.assertEqual(module.statistics("SOS failed to load runtime"), {})


if __name__ == "__main__":
    unittest.main()
