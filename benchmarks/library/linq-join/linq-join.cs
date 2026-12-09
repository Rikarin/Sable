// Port of linq-join.sb.
[Benchmark("library/linq-join")]
static class LibraryLinqJoin {
    sealed record Order(long Customer, long Amount);
    record struct Customer(long Id, long Zone);

    public static Func<string> Setup() {
        checked {
            var orders = new List<Order>();
            var customers = new List<Customer>();
            var wanted = new List<long>();
            for (long i = 0; i < 100000; i++) {
                orders.Add(new Order((i * 7919) % 100000 / 2 * 2, i % 100));
                customers.Add(new Customer(i, i % 7));
                wanted.Add(i * 3);
            }

            return () => Run(orders, customers, wanted);
        }
    }

    static string Run(List<Order> orders, List<Customer> customers, List<long> wanted) {
        checked {
            long total = 0;
            foreach (var (order, customer) in orders.Join(customers, o => o.Customer, c => c.Id, (o, c) => (o, c))) {
                total += order.Amount * customer.Zone;
            }

            foreach (var (customer, order) in customers.LeftJoin(orders, c => c.Id, o => o.Customer, (c, o) => (c, o))) {
                total += order is null ? 1 : order.Amount;
            }

            total += orders.UnionBy(orders, o => o.Customer).Count();
            total += customers.IntersectBy(wanted, c => c.Id).Count();
            total += customers.ExceptBy(wanted, c => c.Id).Count();
            return total.ToString();
        }
    }
}
