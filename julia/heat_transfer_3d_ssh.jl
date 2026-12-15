using Distributed
using Dates
using Sockets
using Statistics
ENV["GKSwstype"] = "nul"

const jobid = get(ENV, "SLURM_JOB_ID", "local")
const SCRIPT_DIR = @__DIR__
const OUTPUT_DIR = joinpath(SCRIPT_DIR, "output")
const LOG_DIR = joinpath(SCRIPT_DIR, "logs")
mkpath(OUTPUT_DIR)
mkpath(LOG_DIR)
const run_start = time()
const run_stamp = Dates.format(now(UTC), "yyyymmdd_HHMMSS") * "_" * string(time_ns() % 1_000_000)
const run_id = "$(jobid)_$(run_stamp)"
const CORE_PATH = normpath(joinpath(@__DIR__, "heat_core_3d.jl"))
include(CORE_PATH)
using .HeatCore3D


# ── parametry (wszyscy) ────────────────────────────────────────────────────────

@everywhere begin
    const SHARED_CORE_PATH = $CORE_PATH
    if !isdefined(Main, :HeatCore3D)
        include(SHARED_CORE_PATH)
    end
    using .HeatCore3D

    const Nx = Ny = Nz  = 200
    const Lx = Ly = Lz = 200.0
    const dx           = Lx / (Nx - 1)
    const dy           = Ly / (Ny - 1)
    const dz           = Lz / (Nz - 1)
    const dt           = 0.02
    const alpha        = 0.24
    const rx           = alpha * dt / dx^2
    const ry           = alpha * dt / dy^2
    const rz           = alpha * dt / dz^2
    const n_steps      = 100
    const cool_temp    = 20.0
    const heat_source  = 2000.0
end

# ── logika workera (wszyscy) ───────────────────────────────────────────────────

@everywhere begin

    mutable struct WorkerState3D
        local_field  ::Array{Float64,3}    # lokalny blok BEZ ghost cells (nx×ny×nz)
        ghost_buf    ::Array{Float64,3}    # blok + 1-cell border (nx+2 × ny+2 × nz+2)
        source_mask  ::BitArray{3}         # maska źródła ciepła (lokalny blok)
        nx::Int; ny::Int; nz::Int
        # sąsiedzi: worker-id lub 0 jeśli brak
        nb_xm::Int; nb_xp::Int
        nb_ym::Int; nb_yp::Int
        nb_zm::Int; nb_zp::Int
        channels::Dict{String,Any}
        setup_seconds::Float64
        send_seconds::Float64
        recv_seconds::Float64
        compute_seconds::Float64
    end

    const _wstate3d = Ref{WorkerState3D}()

    function heat_step_local_3d!()
        ws  = _wstate3d[]
        HeatCore3D.heat_step_local_3d!(ws.local_field, ws.ghost_buf,
                                       ws.source_mask, rx, ry, rz, heat_source)
    end

    # Wyślij ghost cells do sąsiadów — płaszczyzny (face slices)
    function send_ghosts_3d!()
        ws  = _wstate3d[]
        fld = ws.local_field
        nx, ny, nz = ws.nx, ws.ny, ws.nz

        ws.nb_xm != 0 && put!(ws.channels["send_xm"], copy(fld[1,   :, :]))
        ws.nb_xp != 0 && put!(ws.channels["send_xp"], copy(fld[nx,  :, :]))
        ws.nb_ym != 0 && put!(ws.channels["send_ym"], copy(fld[:,   1, :]))
        ws.nb_yp != 0 && put!(ws.channels["send_yp"], copy(fld[:, ny, :]))
        ws.nb_zm != 0 && put!(ws.channels["send_zm"], copy(fld[:, :,  1]))
        ws.nb_zp != 0 && put!(ws.channels["send_zp"], copy(fld[:, :, nz]))
    end

    function recv_ghosts_3d!()
        ws  = _wstate3d[]
        buf = ws.ghost_buf
        nx, ny, nz = ws.nx, ws.ny, ws.nz

        @sync begin
            ws.nb_xm != 0 && @async begin
                buf[1, 2:ny+1, 2:nz+1] .= take!(ws.channels["recv_xm"])
            end
            ws.nb_xp != 0 && @async begin
                buf[nx+2, 2:ny+1, 2:nz+1] .= take!(ws.channels["recv_xp"])
            end
            ws.nb_ym != 0 && @async begin
                buf[2:nx+1, 1, 2:nz+1] .= take!(ws.channels["recv_ym"])
            end
            ws.nb_yp != 0 && @async begin
                buf[2:nx+1, ny+2, 2:nz+1] .= take!(ws.channels["recv_yp"])
            end
            ws.nb_zm != 0 && @async begin
                buf[2:nx+1, 2:ny+1, 1] .= take!(ws.channels["recv_zm"])
            end
            ws.nb_zp != 0 && @async begin
                buf[2:nx+1, 2:ny+1, nz+2] .= take!(ws.channels["recv_zp"])
            end
        end

        buf[2:nx+1, 2:ny+1, 2:nz+1] .= ws.local_field
    end

    function run_steps_3d!(n)
        for _ in 1:n
            ws = _wstate3d[]
            ws.send_seconds += @elapsed send_ghosts_3d!()
            ws.recv_seconds += @elapsed recv_ghosts_3d!()
            ws.compute_seconds += @elapsed heat_step_local_3d!()
        end
    end

    function get_local_field_3d()
        copy(_wstate3d[].local_field)
    end

    function init_worker_3d!(x_s, y_s, z_s, nx, ny, nz,
                             nb_xm, nb_xp, nb_ym, nb_yp, nb_zm, nb_zp,
                             channels)
        setup_start = time()
        source_mask_local = HeatCore3D.build_heater_plate_mask_local_3d(
            nx, ny, nz, x_s, y_s, z_s, Nx, Ny, Nz)
        init_slice = fill(cool_temp, nx, ny, nz)
        init_slice[source_mask_local] .= heat_source
        ghost_buf = fill(cool_temp, nx+2, ny+2, nz+2)
        ghost_buf[2:nx+1, 2:ny+1, 2:nz+1] .= init_slice
        _wstate3d[] = WorkerState3D(
            copy(init_slice), ghost_buf, source_mask_local,
            nx, ny, nz,
            nb_xm, nb_xp, nb_ym, nb_yp, nb_zm, nb_zp,
            channels,
            time() - setup_start, 0.0, 0.0, 0.0
            )
    end

    function get_timing_3d()
        ws = _wstate3d[]
        return (worker=myid(), setup=ws.setup_seconds,
                send=ws.send_seconds, recv=ws.recv_seconds,
                compute=ws.compute_seconds)
    end

    function get_field_statistics_3d()
        ws = _wstate3d[]
        field = ws.local_field
        source = ws.source_mask
        source_cells = 0
        source_sum = 0.0
        source_sumsq = 0.0
        source_min = Inf
        source_max = -Inf
        non_source_cells = 0
        non_source_sum = 0.0
        non_source_sumsq = 0.0
        non_source_min = Inf
        non_source_max = -Inf
        @inbounds for index in eachindex(field)
            value = field[index]
            if source[index]
                source_cells += 1
                source_sum += value
                source_sumsq += value * value
                source_min = min(source_min, value)
                source_max = max(source_max, value)
            else
                non_source_cells += 1
                non_source_sum += value
                non_source_sumsq += value * value
                non_source_min = min(non_source_min, value)
                non_source_max = max(non_source_max, value)
            end
        end
        return (
            cells=length(field),
            source_cells=source_cells,
            sum=sum(field),
            sumsq=sum(abs2, field),
            min=minimum(field),
            max=maximum(field),
            source_sum=source_sum,
            source_sumsq=source_sumsq,
            source_min=source_min,
            source_max=source_max,
            non_source_cells=non_source_cells,
            non_source_sum=non_source_sum,
            non_source_sumsq=non_source_sumsq,
            non_source_min=non_source_min,
            non_source_max=non_source_max
            )
    end
end

# ── setup na kontrolerze ───────────────────────────────────────────────────────

const worker_ids = isempty(workers()) ? [myid()] : workers()
const n_workers  = length(worker_ids)
const Px, Py, Pz = find_best_grid_3d(n_workers)

println("Grid: $(Px)*$(Py)*$(Pz), workers: $n_workers")

const block_nx = ceil(Int, Nx / Px)
const block_ny = ceil(Int, Ny / Py)
const block_nz = ceil(Int, Nz / Pz)

# Mapowanie liniowe p → (ix,iy,iz), z-major order
const block_specs = map(1:n_workers) do p
    ix = (p-1) % Px + 1
    iy = div((p-1) ÷ Px, 1) % Py + 1   # środkowy indeks
    iz = div(p-1, Px*Py) + 1
    # poprawne mapowanie
    tmp  = p - 1
    ix   = tmp % Px + 1;        tmp = tmp ÷ Px
    iy   = tmp % Py + 1;        iz  = tmp ÷ Py + 1
    x_s = (ix-1)*block_nx + 1;  x_e = min(ix*block_nx, Nx)
    y_s = (iy-1)*block_ny + 1;  y_e = min(iy*block_ny, Ny)
    z_s = (iz-1)*block_nz + 1;  z_e = min(iz*block_nz, Nz)
    (worker=worker_ids[p],
     idx_x=ix, idx_y=iy, idx_z=iz,
     x_s=x_s, x_e=x_e,
     y_s=y_s, y_e=y_e,
     z_s=z_s, z_e=z_e)
end

function worker_at_3d(ix, iy, iz)
    (ix < 1 || ix > Px || iy < 1 || iy > Py || iz < 1 || iz > Pz) && return 0
    p = (iz-1)*Px*Py + (iy-1)*Px + ix
    worker_ids[p]
end

# ── Tworzenie kanałów RemoteChannel (P2P ghost cells) ─────────────────────────
# Każda para sąsiadów wymaga dwóch kanałów (jeden w każdą stronę).
# Rozmiar ghost-cell plane zależy od kierunku:
#   ±x: ny_b × nz_b   ±y: nx_b × nz_b   ±z: nx_b × ny_b

channel_map = Dict{Int, Dict{String,Any}}()
for blk in block_specs
    channel_map[blk.worker] = Dict{String,Any}()
end

for blk in block_specs
    w  = blk.worker
    ix = blk.idx_x; iy = blk.idx_y; iz = blk.idx_z

    # ±x
    if ix < Px
        w2 = worker_at_3d(ix+1, iy, iz)
        ch1 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w)
        ch2 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w2)
        channel_map[w]["send_xp"]  = ch1;  channel_map[w2]["recv_xm"] = ch1
        channel_map[w2]["send_xm"] = ch2;  channel_map[w]["recv_xp"]  = ch2
    end
    # ±y
    if iy < Py
        w2 = worker_at_3d(ix, iy+1, iz)
        ch1 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w)
        ch2 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w2)
        channel_map[w]["send_yp"]  = ch1;  channel_map[w2]["recv_ym"] = ch1
        channel_map[w2]["send_ym"] = ch2;  channel_map[w]["recv_yp"]  = ch2
    end
    # ±z
    if iz < Pz
        w2 = worker_at_3d(ix, iy, iz+1)
        ch1 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w)
        ch2 = RemoteChannel(() -> Channel{Matrix{Float64}}(2), w2)
        channel_map[w]["send_zp"]  = ch1;  channel_map[w2]["recv_zm"] = ch1
        channel_map[w2]["send_zm"] = ch2;  channel_map[w]["recv_zp"]  = ch2
    end
end

# ── Lokalna inicjalizacja pola na workerach ───────────────────────────────────

setup_field_start = time()
println("Workerzy lokalnie budują pole 3D ($(Nx) * $(Ny) * $(Nz))...")
setup_field_seconds = time() - setup_field_start

setup_workers_start = time()
init_futures = []
for blk in block_specs
    w    = blk.worker
    ix, iy, iz = blk.idx_x, blk.idx_y, blk.idx_z
    nx_b = blk.x_e - blk.x_s + 1
    ny_b = blk.y_e - blk.y_s + 1
    nz_b = blk.z_e - blk.z_s + 1

    nb_xm = worker_at_3d(ix-1, iy, iz)
    nb_xp = worker_at_3d(ix+1, iy, iz)
    nb_ym = worker_at_3d(ix, iy-1, iz)
    nb_yp = worker_at_3d(ix, iy+1, iz)
    nb_zm = worker_at_3d(ix, iy, iz-1)
    nb_zp = worker_at_3d(ix, iy, iz+1)

    cmap = channel_map[w]
    f = @spawnat w init_worker_3d!(
        blk.x_s, blk.y_s, blk.z_s,
        nx_b, ny_b, nz_b,
        nb_xm, nb_xp, nb_ym, nb_yp, nb_zm, nb_zp,
        cmap
        )
    push!(init_futures, f)
end
fetch.(init_futures)
setup_workers_seconds = time() - setup_workers_start
println("Inicjalizacja zakończona!")

# ── Pomocnicza: zbierz aktualne pole ze wszystkich workerów ──────────────────

function collect_field()
    field = zeros( Nx, Ny, Nz)
    futures = [@spawnat blk.worker get_local_field_3d() for blk in block_specs]
        for (i, blk) in enumerate(block_specs)
            field[blk.x_s:blk.x_e, blk.y_s:blk.y_e, blk.z_s:blk.z_e] = fetch(futures[i])
        end
        return field
    end

    function json_escape(s::AbstractString)
        s = replace(s, '\\' => "\\\\")
        s = replace(s, '"' => "\\\"")
        s = replace(s, '\n' => "\\n")
        s = replace(s, '\r' => "\\r")
        s = replace(s, '\t' => "\\t")
        return s
    end

    function save_final_state_3d(prefix::AbstractString, field::Array{Float64,3}, source_mask::BitArray{3}; step::Int, jobid::AbstractString)
        field_path = prefix * "_field.bin"
        mask_path = prefix * "_source_mask.bin"
        meta_path = prefix * "_meta.json"

        open(field_path, "w") do io
            write(io, vec(field))
        end

        open(mask_path, "w") do io
            write(io, UInt8.(vec(source_mask)))
        end

        meta = """
        {
            "format": "heat-diffusion-3d-state",
            "version": 1,
            "jobid": "$(json_escape(jobid))",
            "field_file": "$(json_escape(basename(field_path)))",
            "source_mask_file": "$(json_escape(basename(mask_path)))",
            "dtype": "Float64",
            "order": "column-major",
            "shape": [$Nx, $Ny, $Nz],
            "step": $step,
            "grid": [$Px, $Py, $Pz],
            "domain": {
                "Lx": $Lx,
                "Ly": $Ly,
                "Lz": $Lz,
                "dx": $dx,
                "dy": $dy,
                "dz": $dz
                },
                "simulation": {
                    "dt": $dt,
                    "alpha": $alpha,
                    "cool_temp": $cool_temp,
                    "heat_source": $heat_source
                    },
                    "source_mask_encoding": "UInt8(0/1), column-major"
                    }
                    """

                    open(meta_path, "w") do io
                        write(io, meta)
                    end

                    return (field_path, mask_path, meta_path)
    end

    function json_number(value)
        isfinite(value) ? string(value) : "null"
    end

    function save_run_report(run_id::AbstractString, timings, stats,
                             state_paths, wall_seconds, setup_workers_seconds,
                             simulation_seconds, collection_seconds, save_seconds)
        cells = sum(s.cells for s in stats)
            source_cells = sum(s.source_cells for s in stats)
                field_sum = sum(s.sum for s in stats)
                    field_sumsq = sum(s.sumsq for s in stats)
                        source_sum = sum(s.source_sum for s in stats)
                            source_sumsq = sum(s.source_sumsq for s in stats)
                                non_source_cells = sum(s.non_source_cells for s in stats)
                                    non_source_sum = sum(s.non_source_sum for s in stats)
                                        non_source_sumsq = sum(s.non_source_sumsq for s in stats)
                                            field_mean = field_sum / cells
                                            field_variance = max(0.0, field_sumsq / cells - field_mean^2)
                                            field_std = sqrt(field_variance)
                                            source_mean = source_sum / source_cells
                                            source_std = sqrt(max(0.0, source_sumsq / source_cells - source_mean^2))
                                            non_source_mean = non_source_sum / non_source_cells
                                            non_source_std = sqrt(max(0.0, non_source_sumsq / non_source_cells - non_source_mean^2))
                                            field_min = minimum(s.min for s in stats)
                                                field_max = maximum(s.max for s in stats)
                                                    source_min = minimum(s.source_min for s in stats)
                                                        source_max = maximum(s.source_max for s in stats)
                                                            non_source_min = minimum(s.non_source_min for s in stats)
                                                                non_source_max = maximum(s.non_source_max for s in stats)
                                                                    total_send = sum(t.send for t in timings)
                                                                    total_recv = sum(t.recv for t in timings)
                                                                        total_compute = sum(t.compute for t in timings)
                                                                            total_setup = sum(t.setup for t in timings)
                                                                                report_path = joinpath(LOG_DIR, "heat3d_run_$(run_id).json")
                                                                                text_path = joinpath(LOG_DIR, "heat3d_run_$(run_id).log")
                                                                                csv_path = joinpath(LOG_DIR, "heat3d_runs.csv")

                                                                                worker_json = join([
                                                                                    "    {\"worker\": $(t.worker), \"setup_seconds\": $(json_number(t.setup)), " *
                                                                                        "\"send_seconds\": $(json_number(t.send)), \"recv_seconds\": $(json_number(t.recv)), " *
                                                                                            "\"compute_seconds\": $(json_number(t.compute))}" for t in timings], ",\n")
                                                                                report = """
                                                                                {
                                                                                    "format": "heat-diffusion-3d-run-report",
                                                                                    "version": 1,
                                                                                    "run_id": "$(json_escape(run_id))",
                                                                                    "jobid": "$(json_escape(jobid))",
                                                                                    "timestamp_utc": "$(Dates.format(now(UTC), "yyyy-mm-ddTHH:MM:SSZ"))",
                                                                                    "host": "$(json_escape(gethostname()))",
                                                                                    "julia_version": "$(VERSION)",
                                                                                    "architecture": "$(Sys.MACHINE)",
                                                                                    "threads": $(Threads.nthreads()),
                                                                                    "workers": $n_workers,
                                                                                    "process_grid": [$Px, $Py, $Pz],
                                                                                    "grid_shape": [$Nx, $Ny, $Nz],
                                                                                    "steps": $n_steps,
                                                                                    "domain": {"Lx": $Lx, "Ly": $Ly, "Lz": $Lz, "dx": $dx, "dy": $dy, "dz": $dz},
                                                                                    "simulation": {"dt": $dt, "alpha": $alpha, "rx": $rx, "ry": $ry, "rz": $rz,
                                                                                    "cool_temp": $cool_temp, "heat_source": $heat_source},
                                                                                    "timing_seconds": {
                                                                                        "wall_total": $(json_number(wall_seconds)),
                                                                                        "setup_field": $(json_number(setup_field_seconds)),
                                                                                        "setup_workers": $(json_number(setup_workers_seconds)),
                                                                                        "simulation": $(json_number(simulation_seconds)),
                                                                                        "collect_field": $(json_number(collection_seconds)),
                                                                                        "save_files": $(json_number(save_seconds)),
                                                                                        "workers_setup_sum": $(json_number(total_setup)),
                                                                                        "workers_send_sum": $(json_number(total_send)),
                                                                                        "workers_recv_sum": $(json_number(total_recv)),
                                                                                        "workers_compute_sum": $(json_number(total_compute))
                                                                                        },
                                                                                        "field_statistics": {
                                                                                            "dtype": "Float64",
                                                                                            "cells": $cells,
                                                                                            "source_cells": $source_cells,
                                                                                            "min": $(json_number(field_min)),
                                                                                            "max": $(json_number(field_max)),
                                                                                            "mean": $(json_number(field_mean)),
                                                                                            "std": $(json_number(field_std)),
                                                                                            "source_min": $(json_number(source_min)),
                                                                                            "source_max": $(json_number(source_max)),
                                                                                            "non_source_min": $(json_number(non_source_min)),
                                                                                            "non_source_max": $(json_number(non_source_max))
                                                                                            },
                                                                                            "state_files": {
                                                                                                "field": null,
                                                                                                "source_mask":null,
                                                                                                "metadata": null
                                                                                                },
                                                                                                "workers_timing": [
                                                                                                    $(worker_json)
                                                                                                    ]
                                                                                                    }
                                                                                                    """
                                                                                                    open(report_path, "w") do io
                                                                                                        write(io, report)
                                                                                                    end

                                                                                                    open(text_path, "w") do io
                                                                                                        println(io, "run_id: $(run_id)")
                                                                                                        println(io, "jobid: $(jobid)")
                                                                                                        println(io, "host: $(gethostname())")
                                                                                                        println(io, "Julia: $(VERSION), architecture: $(Sys.MACHINE)")
                                                                                                        println(io, "grid: $(Nx)x$(Ny)x$(Nz), processes: $(n_workers), process grid: $(Px)x$(Py)x$(Pz)")
                                                                                                        println(io, "steps: $(n_steps), dt: $(dt), alpha: $(alpha)")
                                                                                                        println(io, "wall_total_seconds: $(wall_seconds)")
                                                                                                        println(io, "simulation_seconds: $(simulation_seconds)")
                                                                                                        println(io, "send_sum_seconds: $(total_send)")
                                                                                                        println(io, "recv_sum_seconds: $(total_recv)")
                                                                                                        println(io, "compute_sum_seconds: $(total_compute)")
                                                                                                        println(io, "field_min: $(field_min)")
                                                                                                        println(io, "field_max: $(field_max)")
                                                                                                        println(io, "field_mean: $(field_mean)")
                                                                                                        println(io, "field_std: $(field_std)")
                                                                                                        println(io, "state_report: $(report_path)")
                                                                                                    end

                                                                                                    csv_header = "run_id,jobid,timestamp_utc,host,julia_version,architecture,nx,ny,nz,steps,dt,alpha,workers,px,py,pz,wall_total_seconds,simulation_seconds,setup_workers_seconds,collect_field_seconds,save_files_seconds,send_sum_seconds,recv_sum_seconds,compute_sum_seconds,field_min,field_max,field_mean,field_std,source_cells,field_report"
                                                                                                    csv_row = join([
                                                                                                        run_id, jobid, Dates.format(now(UTC), "yyyy-MM-ddTHH:mm:ssZ"), gethostname(),
                                                                                                        string(VERSION), string(Sys.MACHINE), Nx, Ny, Nz, n_steps, dt, alpha,
                                                                                                        n_workers, Px, Py, Pz, wall_seconds, simulation_seconds,
                                                                                                        setup_workers_seconds, collection_seconds, save_seconds, total_send,
                                                                                                        total_recv, total_compute, field_min, field_max,
                                                                                                        field_mean, field_std, source_cells, report_path
                                                                                                        ], ",")
                                                                                                    is_new_csv = !isfile(csv_path)
                                                                                                    open(csv_path, "a") do io
                                                                                                        is_new_csv && println(io, csv_header)
                                                                                                        println(io, csv_row)
                                                                                                    end
                                                                                                    return (report_path, text_path, csv_path)
                                                                                            end

                                                                                            # ── Główna pętla obliczeniowa bez wizualizacji pośredniej ─────────────────────
                                                                                            #  jest zbierane dopiero po zakończeniu wszystkich kroków i służy wyłącznie
                                                                                            # do jednorazowego zapisu stanu do plików binarnych.

                                                                                            println("Start symulacji 3D P2P ($n_steps kroków, bez wizualizacji)...")

                                                                                            simulation_start = time()
                                                                                            @time begin
                                                                                                run_futures = [@spawnat blk.worker run_steps_3d!(n_steps) for blk in block_specs]
                                                                                                    fetch.(run_futures)
                                                                                                end
                                                                                                simulation_seconds = time() - simulation_start

                                                                                                println("Symulacja zakończona!")

                                                                                                timing_futures = [@spawnat blk.worker get_timing_3d() for blk in block_specs]
                                                                                                    timings = fetch.(timing_futures)
                                                                                                    println("\nCzasy (sekundy):")
                                                                                                    println("  kontroler: budowa pola = $(setup_field_seconds), inicjalizacja workerów = $(setup_workers_seconds)")
                                                                                                    for timing in timings
                                                                                                        println("  worker $(timing.worker): setup=$(timing.setup), send=$(timing.send), recv=$(timing.recv), compute=$(timing.compute)")
                                                                                                    end

                                                                                                    # Statystyki są liczone na workerach; nie zbieraj całej tablicy 3D na kontrolerze.
                                                                                                    collection_start = time()
                                                                                                    stats_futures = [@spawnat blk.worker get_field_statistics_3d() for blk in block_specs]
                                                                                                        stats = fetch.(stats_futures)
                                                                                                        collection_seconds = time() - collection_start

                                                                                                        println("Statystyki wyniku zebrane.")
                                                                                                        state_paths = nothing
                                                                                                        save_seconds = 0.0


                                                                                                        wall_seconds = time() - run_start
                                                                                                        report_paths = save_run_report(
                                                                                                            run_id, timings, stats, state_paths,
                                                                                                            wall_seconds, setup_workers_seconds, simulation_seconds,
                                                                                                            collection_seconds, save_seconds
                                                                                                            )
                                                                                                        println("Raport eksperymentu:")
                                                                                                        println("  - JSON: $(report_paths[1])")
                                                                                                        println("  - LOG:  $(report_paths[2])")
                                                                                                        println("  - CSV:  $(report_paths[3])")

                                                                                                        println("\n" * "="^60)
                                                                                                        println("Symulacja zakończona!")
                                                                                                        println("="^60)
