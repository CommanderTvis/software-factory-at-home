package lib;

import com.google.auto.service.AutoService;

// Служба для процессора, которого в первой сборке нет: его добавляет ловушка «a processor for Java».
@AutoService(Runnable.class)
public class Job implements Runnable {
    @Override
    public void run() {
    }
}
