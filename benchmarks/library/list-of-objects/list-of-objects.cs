// Port of list-of-objects.sb. List<T> has no partition or heap of its own: the
// loops here are the usual ones.
[Benchmark("library/list-of-objects")]
static class LibraryListOfObjects {
    sealed class Node(long id) {
        public readonly long Id = id;
    }

    static int Partition(List<Node> list) {
        var low = 0;
        var high = list.Count;
        while (true) {
            while (low < high && list[low].Id % 3 != 0) low++;
            while (low < high && list[high - 1].Id % 3 == 0) high--;
            if (low >= high) return low;
            high--;
            (list[low], list[high]) = (list[high], list[low]);
            low++;
        }
    }

    static void MakeHeap(List<Node> list) {
        for (var root = list.Count / 2 - 1; root >= 0; root--) {
            var held = list[root];
            var hole = root;
            while (true) {
                var child = 2 * hole + 1;
                if (child >= list.Count) break;
                if (child + 1 < list.Count && list[child + 1].Id > list[child].Id) child++;
                if (list[child].Id <= held.Id) break;
                list[hole] = list[child];
                hole = child;
            }

            list[hole] = held;
        }
    }

    public static string Run() {
        checked {
            var nodes = new List<Node>();
            for (long i = 0; i < 10000; i++) {
                nodes.Add(new Node(i * 7919 % 10000));
            }

            long total = 0;
            for (var round = 0; round < 20; round++) {
                var list = new List<Node>(nodes);
                list.Add(nodes[^1]);
                var kept = 1;
                for (var i = 1; i < list.Count; i++) {
                    if (list[i].Id != list[kept - 1].Id) list[kept++] = list[i];
                }

                list.RemoveRange(kept, list.Count - kept);
                list.Reverse();
                total += list[round].Id;
                total += Partition(list);
                list.Reverse();
                MakeHeap(list);
                total += list[0].Id;
                list.RemoveAll(x => x.Id % 5 == 0);
                list.RemoveAll(x => x.Id % 7 == 0);
                total += list.Count;
            }

            return total.ToString();
        }
    }
}
