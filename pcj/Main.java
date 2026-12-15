import org.pcj.PCJ;
import org.pcj.PcjFuture;
import org.pcj.RegisterStorage;
import org.pcj.StartPoint;
import org.pcj.Storage;

import java.io.File;
import java.io.IOException;
import java.io.PrintWriter;
import java.time.Duration;
import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

@RegisterStorage
public class Main implements StartPoint {

    @SuppressWarnings("unused")
    private double[][] plateN;
    @SuppressWarnings("unused")
    private double[][] plateS;


    @Storage
    enum Vars {
        plateN,
        plateS
    }

    @Override
    public void main() throws Throwable {
        Locale.setDefault(Locale.ENGLISH);
        int nx = Integer.parseInt(PCJ.getProperty("nx"));
        int ny = Integer.parseInt(PCJ.getProperty("ny"));
        int nz = Integer.parseInt(PCJ.getProperty("nz"));
        int steps = Integer.parseInt(PCJ.getProperty("steps"));
        double alpha = Double.parseDouble(PCJ.getProperty("alpha"));
        double ambientTemp = Double.parseDouble(PCJ.getProperty("ambient_temp"));
        double sourceTemp = Double.parseDouble(PCJ.getProperty("source_temp"));
        boolean printOutput = Boolean.parseBoolean(PCJ.getProperty("print"));
        int localThreads = Integer.parseInt(PCJ.getProperty("threads"));
        if (PCJ.myId() == 0) {
            System.err.println("Parameters: ");
            System.err.println("- nx = " + nx);
            System.err.println("- ny = " + ny);
            System.err.println("- nz = " + nz);
            System.err.println("- steps = " + steps);
            System.err.println("- alpha = " + alpha);
            System.err.println("- ambient_temp = " + ambientTemp);
            System.err.println("- source_temp = " + sourceTemp);
            System.err.println("Print output: " + printOutput);
            System.err.println("Number of local threads: " + localThreads);
        }

        Instant startTime = Instant.now();
        double dx = 1.0 / (nx - 1);
        double dy = 1.0 / (ny - 1);
        double dz = 1.0 / (nz - 1);

        double cfl = 1.0 / (2.0 * alpha * (1.0 / (dx * dx) + 1.0 / (dy * dy) + 1.0 / (dz * dz)));
        double dt = cfl * 0.9;

        double alphaX = alpha * dt / (dx * dx);
        double alphaY = alpha * dt / (dy * dy);
        double alphaZ = alpha * dt / (dz * dz);

        int firstZ = PCJ.myId() * (nz / PCJ.threadCount()) + Math.min(PCJ.myId(), nz % PCJ.threadCount());
        int lastZ = (PCJ.myId() + 1) * (nz / PCJ.threadCount()) + Math.min(PCJ.myId() + 1, nz % PCJ.threadCount());

        double[][][] box = new double[lastZ - firstZ + 2][ny + 2][nx + 2];
        double[][][] nextBox = new double[lastZ - firstZ + 2][ny + 2][nx + 2];
        for (int z = 0; z < box.length; z++) {
            for (int y = 0; y < ny + 2; y++) {
                Arrays.fill(box[z][y], ambientTemp);
                Arrays.fill(nextBox[z][y], ambientTemp);
            }
        }

        int sourceX = nx / 2;
        int sourceY = ny / 2;
        int sourceZ = nz / 2;

        int neighbourN = PCJ.myId() == 0 ? -1 : PCJ.myId() - 1;
        int neighbourS = PCJ.myId() == PCJ.threadCount() - 1 ? -1 : PCJ.myId() + 1;

        long initializationTime = Duration.between(startTime, Instant.now()).toNanos();
        if (PCJ.myId() == 0) {
            System.err.printf("Initialization %dx%dx%d box takes %.6f%n", nx, ny, nz, initializationTime / 1e9);
        }
        Instant calcStartTime = Instant.now();

        long onlyComputationTime = 0L;
        try (ExecutorService executor = Executors.newFixedThreadPool(localThreads)) {
            for (int step = 1; step <= steps; step++) {
                if (PCJ.myId() == 0) {
                    if (step % (steps / 10) == 0) {
                        System.err.printf("- step %d/%d started after %.6f...%n", step, steps,
                                Duration.between(startTime, Instant.now()).toNanos() / 1e9);
                    }
                }

                if (firstZ <= sourceZ && sourceZ < lastZ) {
                    box[sourceZ - firstZ + 1][sourceY + 1][sourceX + 1] = sourceTemp;
                }

                if (neighbourN >= 0) {
                    PCJ.asyncPut(box[1], neighbourN, Vars.plateS);
                }
                if (neighbourS >= 0) {
                    PCJ.asyncPut(box[box.length - 2], neighbourS, Vars.plateN);
                }

                if (neighbourN >= 0) {
                    PCJ.waitFor(Vars.plateN);
                    box[0] = plateN;
                }
                if (neighbourS >= 0) {
                    PCJ.waitFor(Vars.plateS);
                    box[box.length - 1] = plateS;
                }

                Instant startStep = Instant.now();
                List<Future<?>> futures = new ArrayList<>();
                for (int z = 1; z < box.length - 1; z++) {
                    int _z = z;
                    double[][][] _nextBox = nextBox;
                    double[][][] _box = box;
                    futures.add(executor.submit(() -> {
                        for (int y = 1; y <= ny; y++) {
                            for (int x = 1; x <= nx; x++) {
                                _nextBox[_z][y][x] = _box[_z][y][x]
                                        + alphaX * (_box[_z][y][x - 1] - 2 * _box[_z][y][x] + _box[_z][y][x + 1])
                                        + alphaY * (_box[_z][y - 1][x] - 2 * _box[_z][y][x] + _box[_z][y + 1][x])
                                        + alphaZ * (_box[_z - 1][y][x] - 2 * _box[_z][y][x] + _box[_z + 1][y][x]);
                            }
                        }
                    }));
                }
                for (Future<?> future : futures) {
                    future.get();
                }
                onlyComputationTime += Duration.between(startStep, Instant.now()).toNanos();
                double[][][] tmpBox = box;
                box = nextBox;
                nextBox = tmpBox;
            }
        }
        PCJ.barrier();
        long simulationTime = Duration.between(calcStartTime, Instant.now()).toNanos();
        if (PCJ.myId() == 0) {
            System.err.printf("Computation takes %.6f%n", onlyComputationTime / 1e9);
            System.err.printf("Simulation takes %.6f%n", simulationTime / 1e9);
        }

        long printOutputTime = 0L;
        if (printOutput) {
            Instant printStartTime = Instant.now();
            String filename = String.format("output_%dx%dx%d_%d_%02d-%02d.txt", nx, ny, nz, steps,
                    PCJ.threadCount(), PCJ.myId());
            try (PrintWriter printWriter = new PrintWriter(filename)) {
                for (int z = 1; z < box.length - 1; z++) {
                    for (int y = 1; y <= ny; y++) {
                        for (int x = 1; x <= nx; x++) {
                            printWriter.printf("%6.2f ", box[z][y][x]);
                        }
                        printWriter.println();
                    }
                    printWriter.println();
                }
            }
            PCJ.barrier();
            if (PCJ.myId() == 0) {
                printOutputTime = Duration.between(printStartTime, Instant.now()).toNanos();
                System.err.printf("Print output takes %.6f%n", printOutputTime / 1e9);
            }
        }
        long totalExecutionTime = Duration.between(startTime, Instant.now()).toNanos();
        if (PCJ.myId() == 0) {
            System.err.printf("Total execution time: %.6f%n", totalExecutionTime / 1e9);
        }
        for (int i = 0; i < PCJ.threadCount(); ++i) {
            if (PCJ.myId() == i) {
                System.out.printf("%d;%d;%d;%d;%d;%d;%d;%.6f;%.6f;%.6f;%.6f;%.6f\n",
                        PCJ.myId(), PCJ.threadCount(), localThreads, nx, ny, nz, steps,
                        initializationTime / 1e9, onlyComputationTime / 1e9, simulationTime / 1e9, printOutputTime / 1e9,
                        totalExecutionTime / 1e9);
            }
            PCJ.barrier();
        }
    }

    public static void main(String[] args) throws IOException {
        Locale.setDefault(Locale.ENGLISH);
        if (args.length < 7) {
            System.err.println("<nodes.txt> <nx> <ny> <nz> <steps> <alpha> <ambient_temp> <source_temp>");
            System.exit(1);
        }
        if (!new File(args[0]).isFile()) {
            System.err.println("File not found: '" + args[0] + "'!");
            System.exit(1);
        }
        try {
            Integer.parseInt(args[1]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <nx> must be an integer: '" + args[1] + "' given!");
            System.exit(1);
        }
        try {
            Integer.parseInt(args[2]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <ny> must be an integer: '" + args[2] + "' given!");
            System.exit(1);
        }
        try {
            Integer.parseInt(args[3]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <nz> must be an integer: '" + args[3] + "' given!");
            System.exit(1);
        }
        try {
            Integer.parseInt(args[4]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <steps> must be an integer: '" + args[4] + "' given!");
            System.exit(1);
        }
        try {
            Double.parseDouble(args[5]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <alpha> must be proper double: '" + args[5] + "' given!");
            System.exit(1);
        }
        try {
            Double.parseDouble(args[6]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <ambient_temp> must be proper double: '" + args[6] + "' given!");
            System.exit(1);
        }
        try {
            Double.parseDouble(args[7]);
        } catch (NumberFormatException e) {
            System.err.println("Argument <source_temp> must be proper double: '" + args[7] + "' given!");
            System.exit(1);
        }
        PCJ.executionBuilder(Main.class)
                .addNodes(new File(args[0]))
                .addProperty("nx", args[1])
                .addProperty("ny", args[2])
                .addProperty("nz", args[3])
                .addProperty("steps", args[4])
                .addProperty("alpha", args[5])
                .addProperty("ambient_temp", args[6])
                .addProperty("source_temp", args[7])
                .addProperty("print", System.getProperty("print", "false"))
                .addProperty("threads", System.getProperty("threads", "" + Runtime.getRuntime().availableProcessors()))
                .deploy();
    }
}
