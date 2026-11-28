namespace App.Web {
    public class MeasurementCases {
        public int Counter {
            get {
                int Local(int x) { return x > 0 ? 1 : 0; }
                return Local(1);
            }
        }
        public int Expression => 1 > 0 ? 1 : 0;
    }
}
