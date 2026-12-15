module HeatCore3D

export find_best_grid_3d,
       block_bounds_3d,
       build_heater_plate_mask_3d,
       build_heater_plate_mask_local_3d,
       heat_step_local_3d!

function find_best_grid_3d(n)
    best = (1, 1, n)
    best_ratio = Float64(n)
    cr = ceil(Int, n^(1 / 3))
    for pz in cr:-1:1
        n % pz != 0 && continue
        rem_xy = div(n, pz)
        sq = ceil(Int, sqrt(rem_xy))
        for py in sq:-1:1
            rem_xy % py != 0 && continue
            px = div(rem_xy, py)
            ratio = max(px, py, pz) / min(px, py, pz)
            if ratio < best_ratio
                best_ratio = ratio
                best = (px, py, pz)
            end
        end
    end
    return best
end

function block_bounds_3d(p, px, py, pz, nx, ny, nz)
    block_nx = ceil(Int, nx / px)
    block_ny = ceil(Int, ny / py)
    block_nz = ceil(Int, nz / pz)
    tmp = p - 1
    ix = tmp % px + 1
    tmp ÷= px
    iy = tmp % py + 1
    iz = tmp ÷ py + 1
    x_s = (ix - 1) * block_nx + 1
    x_e = min(ix * block_nx, nx)
    y_s = (iy - 1) * block_ny + 1
    y_e = min(iy * block_ny, ny)
    z_s = (iz - 1) * block_nz + 1
    z_e = min(iz * block_nz, nz)
    return (ix=ix, iy=iy, iz=iz, x_s=x_s, x_e=x_e,
            y_s=y_s, y_e=y_e, z_s=z_s, z_e=z_e)
end

function build_heater_plate_mask_3d(nx, ny, nz)
    mask = falses(nx, ny, nz)
    plate_x = max(1, (2 * nx) ÷ 3)
    plate_y = max(1, (2 * ny) ÷ 3)
    plate_z = max(1, nz ÷ 30)
    x_s = (nx - plate_x) ÷ 2 + 1
    y_s = (ny - plate_y) ÷ 2 + 1
    mask[x_s:x_s + plate_x - 1, y_s:y_s + plate_y - 1, 1:plate_z] .= true
    return mask
end

function build_heater_plate_mask_local_3d(nx, ny, nz, x_s, y_s, z_s, Nx, Ny, Nz)
    mask = falses(nx, ny, nz)
    plate_x = max(1, (2 * Nx) ÷ 3)
    plate_y = max(1, (2 * Ny) ÷ 3)
    plate_z = max(1, Nz ÷ 30)
    plate_x_s = (Nx - plate_x) ÷ 2 + 1
    plate_y_s = (Ny - plate_y) ÷ 2 + 1
    plate_x_e = plate_x_s + plate_x - 1
    plate_y_e = plate_y_s + plate_y - 1

    x_first = max(x_s, plate_x_s)
    x_last = min(x_s + nx - 1, plate_x_e)
    y_first = max(y_s, plate_y_s)
    y_last = min(y_s + ny - 1, plate_y_e)
    z_first = max(z_s, 1)
    z_last = min(z_s + nz - 1, plate_z)

    if x_first <= x_last && y_first <= y_last && z_first <= z_last
        mask[x_first-x_s+1:x_last-x_s+1,
             y_first-y_s+1:y_last-y_s+1,
             z_first-z_s+1:z_last-z_s+1] .= true
    end
    return mask
end

function heat_step_local_3d!(local_field, ghost_buf, source_mask,
                             rx, ry, rz, heat_source)
    nx, ny, nz = size(local_field)
    Threads.@threads :static for k in 2:nz + 1
        for j in 2:ny + 1
            @simd for i in 2:nx + 1
                local_field[i - 1, j - 1, k - 1] = ghost_buf[i, j, k] +
                    rx * (ghost_buf[i + 1, j, k] + ghost_buf[i - 1, j, k] - 2 * ghost_buf[i, j, k]) +
                    ry * (ghost_buf[i, j + 1, k] + ghost_buf[i, j - 1, k] - 2 * ghost_buf[i, j, k]) +
                    rz * (ghost_buf[i, j, k + 1] + ghost_buf[i, j, k - 1] - 2 * ghost_buf[i, j, k])
            end
        end
    end
    local_field[source_mask] .= heat_source
    return local_field
end

end
