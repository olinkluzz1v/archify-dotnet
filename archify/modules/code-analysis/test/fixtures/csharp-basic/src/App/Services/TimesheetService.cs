namespace App.Services {
    public class TimesheetService {
        private readonly App.Data.TimesheetStore store = new App.Data.TimesheetStore();
        public void Submit() {
            store.Save();
            var approval = new ApprovalService();
            approval.Notify();
        }
    }
    public class ApprovalService {
        public void Notify() {
            var audit = new App.Data.AuditLog();
            audit.Write();
        }
    }
}
