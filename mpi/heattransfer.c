#include <mpi.h>
#include <omp.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <limits.h>

int main(int argc, char *argv[]) {
    int provided;
    MPI_Init_thread(&argc, &argv, MPI_THREAD_FUNNELED, &provided);
    if (provided < MPI_THREAD_FUNNELED) {
        fprintf(stderr, "MPI_THREAD_FUNNELED not supported.\n");
        MPI_Abort(MPI_COMM_WORLD, 1);
        return 1;
    }
    omp_set_dynamic(0);

    int rank, size;
    MPI_Comm_rank(MPI_COMM_WORLD, &rank);
    MPI_Comm_size(MPI_COMM_WORLD, &size);

    if (argc < 8) {
        if (rank == 0) {
            fprintf(stderr, "Usage: %s <nx> <ny> <nz> <steps> <alpha> <ambient_temp> <source_temp> [print]\n", argv[0]);
	}
        MPI_Finalize();
        return 1;
    }

    int nx = atoi(argv[1]);
    int ny = atoi(argv[2]);
    int nz = atoi(argv[3]);
    int steps = atoi(argv[4]);
    double alpha = atof(argv[5]);
    double ambientTemp = atof(argv[6]);
    double sourceTemp = atof(argv[7]);
    int printOutput = argc > 8 && (strcmp(argv[8], "true") == 0 || strcmp(argv[8], "1") == 0);
    int localThreads = omp_get_max_threads();

    if (nx < 2 || ny < 2 || nz < 2 || steps < 1 || !(alpha > 0) ||
            size > nz || ((long long)nx + 2) * ((long long)ny + 2) > INT_MAX) {
        if (rank == 0) {
            fprintf(stderr, "Invalid parameters: require nx,ny,nz >= 2, steps >= 1, alpha > 0, processes <= nz and plane size <= INT_MAX.\n");
	}
        MPI_Finalize();
        return 1;
    }

    if (rank == 0) {
        fprintf(stderr, "Parameters:\n");
        fprintf(stderr, "- nx = %d\n- ny = %d\n- nz = %d\n", nx, ny, nz);
        fprintf(stderr, "- steps = %d\n- alpha = %g\n", steps, alpha);
        fprintf(stderr, "- ambient_temp = %g\n- source_temp = %g\n", ambientTemp, sourceTemp);
        fprintf(stderr, "Print output: %s\n", printOutput ? "true" : "false");
        fprintf(stderr, "Number of local threads: %d\n", localThreads);
    }

    double startTime = MPI_Wtime();
    double dx = 1.0 / (nx - 1);
    double dy = 1.0 / (ny - 1);
    double dz = 1.0 / (nz - 1);

    double cfl = 1.0 / (2.0 * alpha * (1.0 / (dx * dx) + 1.0 / (dy * dy) + 1.0 / (dz * dz)));
    double dt = cfl * 0.9;

    double alphaX = alpha * dt / (dx * dx);
    double alphaY = alpha * dt / (dy * dy);
    double alphaZ = alpha * dt / (dz * dz);

    int remainder = nz % size;
    int firstZ = rank * (nz / size) + (rank < remainder ? rank : remainder);
    int lastZ = (rank + 1) * (nz / size) + (rank + 1 < remainder ? rank + 1 : remainder);
    int localNz = lastZ - firstZ;

    // Contiguous memory, with the same box[z][y][x] indexing as in Java.
    double (*box)[ny + 2][nx + 2] = malloc((localNz + 2LL) * sizeof(*box));
    double (*nextBox)[ny + 2][nx + 2] = malloc((localNz + 2LL) * sizeof(*nextBox));
    if (box == NULL || nextBox == NULL) {
        fprintf(stderr, "Process %d: not enough memory.\n", rank);
        MPI_Abort(MPI_COMM_WORLD, 1);
        return 1;
    }

    for (int z = 0; z < localNz + 2; z++) {
        for (int y = 0; y < ny + 2; y++) {
            for (int x = 0; x < nx + 2; x++) {
                box[z][y][x] = ambientTemp;
                nextBox[z][y][x] = ambientTemp;
            }
        }
    }

    int sourceX = nx / 2;
    int sourceY = ny / 2;
    int sourceZ = nz / 2;

    int neighbourN = rank == 0 ? MPI_PROC_NULL : rank - 1;
    int neighbourS = rank == size - 1 ? MPI_PROC_NULL : rank + 1;
    int plateSize = (ny + 2) * (nx + 2);

    int sourceLocalZ = firstZ <= sourceZ && sourceZ < lastZ
                     ? sourceZ - firstZ + 1 : -1;

    double initializationTime = MPI_Wtime() - startTime;
    if (rank == 0) {
        fprintf(stderr, "Initialization %dx%dx%d box takes %.6f\n", nx, ny, nz, initializationTime);
    }

    double calcStartTime = MPI_Wtime();
    double onlyComputationTime = 0.0;
    int printEvery = steps >= 10 ? steps / 10 : 1;

    MPI_Request requests[4];

    double startStep = 0.0;

    #pragma omp parallel
    {
        #pragma omp master
        {
            localThreads = omp_get_num_threads();
        }

        for (int step = 1; step <= steps; step++) {
            #pragma omp master
            {
                if (rank == 0 && step % printEvery == 0)
                    fprintf(stderr, "- step %d/%d started after %.6f...\n",
                            step, steps, MPI_Wtime() - startTime);

                const double *sendN = &box[1][0][0];
                const double *sendS = &box[localNz][0][0];

                // Set the source before posting sends; never modify active buffers.
                if (sourceLocalZ >= 1)
                    box[sourceLocalZ][sourceY + 1][sourceX + 1] = sourceTemp;

                MPI_Irecv(box[0], plateSize, MPI_DOUBLE,
                          neighbourN, 1, MPI_COMM_WORLD, &requests[0]);
                MPI_Irecv(box[localNz + 1], plateSize, MPI_DOUBLE,
                          neighbourS, 0, MPI_COMM_WORLD, &requests[1]);
                MPI_Isend(sendN, plateSize, MPI_DOUBLE,
                          neighbourN, 0, MPI_COMM_WORLD, &requests[2]);
                MPI_Isend(sendS, plateSize, MPI_DOUBLE,
                          neighbourS, 1, MPI_COMM_WORLD, &requests[3]);

                MPI_Waitall(4, requests, MPI_STATUSES_IGNORE);

                startStep = MPI_Wtime();
            }

            // All halo data must be ready before starting computation.
            #pragma omp barrier

            #pragma omp for schedule(static)
            for (int z = 1; z <= localNz; z++) {
                for (int y = 1; y <= ny; y++) {
                    for (int x = 1; x <= nx; x++) {
                        nextBox[z][y][x] = box[z][y][x]
                            + alphaX * (box[z][y][x - 1] - 2 * box[z][y][x] + box[z][y][x + 1])
                            + alphaY * (box[z][y - 1][x] - 2 * box[z][y][x] + box[z][y + 1][x])
                            + alphaZ * (box[z - 1][y][x] - 2 * box[z][y][x] + box[z + 1][y][x]);
                    }
                }
            }

            // The implicit barrier at the end of omp for completes all layers.
            #pragma omp master
            {
                onlyComputationTime += MPI_Wtime() - startStep;

                double (*tmpBox)[ny + 2][nx + 2] = box;
                box = nextBox;
                nextBox = tmpBox;
            }

            // Publish the swapped arrays before the next iteration.
            #pragma omp barrier
        }
    }

    MPI_Barrier(MPI_COMM_WORLD);
    double simulationTime = MPI_Wtime() - calcStartTime;
    if (rank == 0) {
        fprintf(stderr, "Computation takes %.6f\n", onlyComputationTime);
        fprintf(stderr, "Simulation takes %.6f\n", simulationTime);
    }

    double printOutputTime = 0.0;
    if (printOutput) {
        double printStartTime = MPI_Wtime();
        char filename[128];
        snprintf(filename, sizeof(filename), "output_%dx%dx%d_%d_%02d-%02d.txt",
                 nx, ny, nz, steps, size, rank);
        FILE *file = fopen(filename, "w");
        if (file == NULL) {
            perror(filename);
            MPI_Abort(MPI_COMM_WORLD, 1);
            return 1;
        }

        for (int z = 1; z <= localNz; z++) {
            for (int y = 1; y <= ny; y++) {
                for (int x = 1; x <= nx; x++)
                    fprintf(file, "%6.2f ", box[z][y][x]);
                fprintf(file, "\n");
            }
            fprintf(file, "\n");
        }
        fclose(file);
        MPI_Barrier(MPI_COMM_WORLD);
        if (rank == 0) {
            printOutputTime = MPI_Wtime() - printStartTime;
            fprintf(stderr, "Print output takes %.6f\n", printOutputTime);
        }
    }

    double totalExecutionTime = MPI_Wtime() - startTime;
    if (rank == 0)
        fprintf(stderr, "Total execution time: %.6f\n", totalExecutionTime);

    for (int i = 0; i < size; i++) {
        if (rank == i) {
            printf("%d;%d;%d;%d;%d;%d;%d;%.6f;%.6f;%.6f;%.6f;%.6f\n",
                   rank, size, localThreads, nx, ny, nz, steps,
                   initializationTime, onlyComputationTime, simulationTime,
                   printOutputTime, totalExecutionTime);
            fflush(stdout);
        }
        MPI_Barrier(MPI_COMM_WORLD);
    }

    free(box);
    free(nextBox);
    MPI_Finalize();
    return 0;
}

