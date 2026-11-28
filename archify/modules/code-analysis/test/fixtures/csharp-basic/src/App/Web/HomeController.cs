namespace App.Web {
    public class HomeController {
        public object Index() {
            var service = new App.Services.TimesheetService();
            service.Submit();
            var time = Core.Clock.Now();
            var nested = new Core.Clock.Nested();
            return time;
        }
        public object Missing() {
            // External package never restored: must stay unbound evidence.
            return new Newtonsoft.Json.JsonConvert();
        }
        public string MissingStatic(object value) {
            return Newtonsoft.Json.JsonConvert.SerializeObject(value);
        }
        public int Complex(int x) {
            var result = 0;
            if (x > 0) { result += 1; }
            for (var i = 0; i < x; i++) {
                if (i % 2 == 0) { result += i; }
            }
            return x switch { 0 => 0, 1 => 1, _ => result };
        }
    }
}
